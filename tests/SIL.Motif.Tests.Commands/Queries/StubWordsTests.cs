using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>Unit, streaming-lexicon, and zero-parse corpus tests for stub-only readings (#858).</summary>
[Collection("Environment")]
public sealed class StubWordsTests : IDisposable
{
    private const string StubAForm = "00000000-0000-0000-0000-0000000085a1";
    private const string StubAMsa = "00000000-0000-0000-0000-0000000085b1";
    private const string StubAEntry = "00000000-0000-0000-0000-0000000085e1";
    private const string StubBForm = "00000000-0000-0000-0000-0000000085a2";
    private const string StubBMsa = "00000000-0000-0000-0000-0000000085b2";
    private const string StubBEntry = "00000000-0000-0000-0000-0000000085e2";
    private const string RealForm = "00000000-0000-0000-0000-0000000085a3";
    private const string RealMsa = "00000000-0000-0000-0000-0000000085b3";
    private const string RealEntry = "00000000-0000-0000-0000-0000000085e3";
    private const string InflForm = "00000000-0000-0000-0000-0000000085a4";
    private const string InflMsa = "00000000-0000-0000-0000-0000000085b4";
    private const string InflEntry = "00000000-0000-0000-0000-0000000085e4";
    private const string UnknownMsa = "abcdef12-0000-0000-0000-0000000085ff";
    private const string GrammarDigest = "sha256:4444444444444444444444444444444444444444444444444444444444444444";
    private const string ParserDigest = "sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd";

    private readonly string _root = MachineScope.Scratch("SIL.Motif.StubWordsTests", Guid.NewGuid().ToString("N"));
    private string CacheRoot => Path.Combine(_root, "cache");

    public StubWordsTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static ReadingMorph Morph(string msa, string? entry, string? kind, bool isStub, string? gloss = null) =>
        new(msa, msa, "", new MorphPlace.Unplaced("morph_spans_absent"),
            Lexicon: entry is null ? null
                : new MorphLexicon(true, entry, entry, kind, null,
                    Senses: gloss is null ? [] : [new LexiconSense(msa + "-s", new Dictionary<string, string?> { ["en"] = gloss })],
                    GlossWritingSystem: "en",
                    IsStub: isStub));

    private static WordReadings ReadingsOf(string state, params WordReading[] readings) => new(state, readings);

    [Fact]
    public void StubReadingsClassifiesStubOnlyMixedUnparsedAndNotParsed()
    {
        Assert.True(ReadingColumns.IsColumn(ReadingColumns.StubOnly));
        Assert.False(ReadingColumns.RequiresSpans(ReadingColumns.StubOnly));
        Assert.False(ReadingColumns.IsMulti(ReadingColumns.StubOnly));

        var stubA = Morph(StubAMsa, StubAEntry, MorphKinds.Stem, isStub: true);
        var stubB = Morph(StubBMsa, StubBEntry, MorphKinds.Stem, isStub: true);
        var real = Morph(RealMsa, RealEntry, MorphKinds.Stem, isStub: false, gloss: "real");
        var infl = Morph(InflMsa, InflEntry, MorphKinds.Inflectional, isStub: false, gloss: "PL");
        var unknown = Morph(UnknownMsa, entry: null, kind: null, isStub: false);

        Assert.True(StubReadings.Classify(ReadingsOf(ReadingStates.Parsed, new WordReading([stubA]))));
        Assert.True(StubReadings.Classify(ReadingsOf(ReadingStates.Parsed, new WordReading([stubA, infl]))));
        Assert.True(StubReadings.Classify(ReadingsOf(ReadingStates.Parsed, new WordReading([stubA]), new WordReading([stubB]))));
        Assert.True(StubReadings.Classify(ReadingsOf(ReadingStates.Parsed, new WordReading([stubA, unknown]))));

        // Mixed stub and non-stub readings do not count as stub-only.
        Assert.False(StubReadings.Classify(ReadingsOf(ReadingStates.Parsed, new WordReading([stubA]), new WordReading([real]))));
        // Non-stub reading, unknown-only reading, and zero-reading states are false.
        Assert.False(StubReadings.Classify(ReadingsOf(ReadingStates.Parsed, new WordReading([real, infl]))));
        Assert.False(StubReadings.Classify(ReadingsOf(ReadingStates.Parsed, new WordReading([unknown]))));
        Assert.False(StubReadings.Classify(ReadingsOf(ReadingStates.None)));
        Assert.False(StubReadings.Classify(ReadingsOf(ReadingStates.Unsegmentable)));
        Assert.False(StubReadings.Classify(ReadingsOf(ReadingStates.Failed)));
        // Missing or unparsed-by-budget words stay null.
        Assert.Null(StubReadings.Classify(ReadingsOf(ReadingStates.NotParsed)));
        Assert.Null(StubReadings.Classify(null));
    }

    [Fact]
    public void FwdataLexiconClassifiesStubEntryShapesFromXml()
    {
        var path = Path.Combine(_root, "synthetic-stubs.fwdata");
        File.WriteAllText(path, $$"""
            <?xml version="1.0" encoding="utf-8"?>
            <languageproject version="{{FwdataLexicon.SupportedVersion}}">
              <rt class="LangProject" guid="00000000-0000-0000-0000-000000000001">
                <CurAnalysisWss><Uni>en</Uni></CurAnalysisWss>
                <AnalysisWss><Uni>en fr</Uni></AnalysisWss>
                <CurVernWss><Uni>ta</Uni></CurVernWss>
              </rt>
              <rt class="MoMorphType" guid="d7f713e8-e8cf-11d3-9764-00c04f186933">
                <Name><AUni ws="en">stem</AUni></Name>
              </rt>
              <rt class="PartOfSpeech" guid="00000000-0000-0000-0000-000000000101">
                <Name><AUni ws="en">Noun</AUni></Name>
              </rt>
              <rt class="MoInflClass" guid="00000000-0000-0000-0000-000000000102">
                <Name><AUni ws="en">Class 1</AUni></Name>
              </rt>
              <rt class="CmPossibility" guid="00000000-0000-0000-0000-000000000103">
                <Name><AUni ws="en">Exc</AUni></Name>
              </rt>
              <rt class="FsClosedFeature" guid="00000000-0000-0000-0000-000000000104">
                <Name><AUni ws="en">Num</AUni></Name>
              </rt>
              <rt class="FsSymFeatVal" guid="00000000-0000-0000-0000-000000000105">
                <Name><AUni ws="en">SG</AUni></Name>
              </rt>
              <rt class="FsClosedValue" guid="00000000-0000-0000-0000-000000000106">
                <Feature><objsur guid="00000000-0000-0000-0000-000000000104" t="r" /></Feature>
                <Value><objsur guid="00000000-0000-0000-0000-000000000105" t="r" /></Value>
              </rt>
              <rt class="FsFeatStruc" guid="00000000-0000-0000-0000-000000000107">
                <FeatureSpecs><objsur guid="00000000-0000-0000-0000-000000000106" t="o" /></FeatureSpecs>
              </rt>
              <rt class="FsFeatStruc" guid="00000000-0000-0000-0000-000000000108" />

              <!-- 1. Bare stub: no senses, bare MoStemMsa -->
              <rt class="LexEntry" guid="00000000-0000-0000-0000-000000001001">
                <LexemeForm><objsur guid="00000000-0000-0000-0000-000000002001" t="o" /></LexemeForm>
                <MorphoSyntaxAnalyses><objsur guid="00000000-0000-0000-0000-000000003001" t="o" /></MorphoSyntaxAnalyses>
              </rt>
              <rt class="MoStemAllomorph" guid="00000000-0000-0000-0000-000000002001">
                <Form><AUni ws="ta">bare</AUni></Form>
                <MorphType><objsur guid="d7f713e8-e8cf-11d3-9764-00c04f186933" t="r" /></MorphType>
              </rt>
              <rt class="MoStemMsa" guid="00000000-0000-0000-0000-000000003001" />

              <!-- 2. Blank-gloss stub with empty FsFeatStruc and placeholder *** gloss -->
              <rt class="LexEntry" guid="00000000-0000-0000-0000-000000001002">
                <LexemeForm><objsur guid="00000000-0000-0000-0000-000000002002" t="o" /></LexemeForm>
                <MorphoSyntaxAnalyses><objsur guid="00000000-0000-0000-0000-000000003002" t="o" /></MorphoSyntaxAnalyses>
                <Senses><objsur guid="00000000-0000-0000-0000-000000004002" t="o" /></Senses>
              </rt>
              <rt class="MoStemAllomorph" guid="00000000-0000-0000-0000-000000002002">
                <Form><AUni ws="ta">blank</AUni></Form>
              </rt>
              <rt class="MoStemMsa" guid="00000000-0000-0000-0000-000000003002">
                <MsFeatures><objsur guid="00000000-0000-0000-0000-000000000108" t="o" /></MsFeatures>
              </rt>
              <rt class="LexSense" guid="00000000-0000-0000-0000-000000004002">
                <MorphoSyntaxAnalysis><objsur guid="00000000-0000-0000-0000-000000003002" t="r" /></MorphoSyntaxAnalysis>
                <Gloss><AUni ws="en">  </AUni><AUni ws="fr">***</AUni></Gloss>
              </rt>

              <!-- 3. Non-default WS gloss -> not a stub -->
              <rt class="LexEntry" guid="00000000-0000-0000-0000-000000001003">
                <MorphoSyntaxAnalyses><objsur guid="00000000-0000-0000-0000-000000003003" t="o" /></MorphoSyntaxAnalyses>
                <Senses><objsur guid="00000000-0000-0000-0000-000000004003" t="o" /></Senses>
              </rt>
              <rt class="MoStemMsa" guid="00000000-0000-0000-0000-000000003003" />
              <rt class="LexSense" guid="00000000-0000-0000-0000-000000004003">
                <Gloss><AUni ws="fr">maison</AUni></Gloss>
              </rt>

              <!-- 4. Definition only -> not a stub -->
              <rt class="LexEntry" guid="00000000-0000-0000-0000-000000001004">
                <MorphoSyntaxAnalyses><objsur guid="00000000-0000-0000-0000-000000003004" t="o" /></MorphoSyntaxAnalyses>
                <Senses><objsur guid="00000000-0000-0000-0000-000000004004" t="o" /></Senses>
              </rt>
              <rt class="MoStemMsa" guid="00000000-0000-0000-0000-000000003004" />
              <rt class="LexSense" guid="00000000-0000-0000-0000-000000004004">
                <Definition><AStr ws="en"><Run ws="en">a dwelling</Run></AStr></Definition>
              </rt>

              <!-- 5. Subsense gloss -> not a stub -->
              <rt class="LexEntry" guid="00000000-0000-0000-0000-000000001005">
                <MorphoSyntaxAnalyses><objsur guid="00000000-0000-0000-0000-000000003005" t="o" /></MorphoSyntaxAnalyses>
                <Senses><objsur guid="00000000-0000-0000-0000-000000004005" t="o" /></Senses>
              </rt>
              <rt class="MoStemMsa" guid="00000000-0000-0000-0000-000000003005" />
              <rt class="LexSense" guid="00000000-0000-0000-0000-000000004005">
                <Senses><objsur guid="00000000-0000-0000-0000-000000004015" t="o" /></Senses>
              </rt>
              <rt class="LexSense" guid="00000000-0000-0000-0000-000000004015">
                <Gloss><AUni ws="en">sub</AUni></Gloss>
              </rt>

              <!-- 6. POS set -> not a stub -->
              <rt class="LexEntry" guid="00000000-0000-0000-0000-000000001006">
                <MorphoSyntaxAnalyses><objsur guid="00000000-0000-0000-0000-000000003006" t="o" /></MorphoSyntaxAnalyses>
              </rt>
              <rt class="MoStemMsa" guid="00000000-0000-0000-0000-000000003006">
                <PartOfSpeech><objsur guid="00000000-0000-0000-0000-000000000101" t="r" /></PartOfSpeech>
              </rt>

              <!-- 7. InflectionClass set -> not a stub -->
              <rt class="LexEntry" guid="00000000-0000-0000-0000-000000001007">
                <MorphoSyntaxAnalyses><objsur guid="00000000-0000-0000-0000-000000003007" t="o" /></MorphoSyntaxAnalyses>
              </rt>
              <rt class="MoStemMsa" guid="00000000-0000-0000-0000-000000003007">
                <InflectionClass><objsur guid="00000000-0000-0000-0000-000000000102" t="r" /></InflectionClass>
              </rt>

              <!-- 8. Non-empty MsFeatures -> not a stub -->
              <rt class="LexEntry" guid="00000000-0000-0000-0000-000000001008">
                <MorphoSyntaxAnalyses><objsur guid="00000000-0000-0000-0000-000000003008" t="o" /></MorphoSyntaxAnalyses>
              </rt>
              <rt class="MoStemMsa" guid="00000000-0000-0000-0000-000000003008">
                <MsFeatures><objsur guid="00000000-0000-0000-0000-000000000107" t="o" /></MsFeatures>
              </rt>

              <!-- 9. ProdRestrict set -> not a stub -->
              <rt class="LexEntry" guid="00000000-0000-0000-0000-000000001009">
                <MorphoSyntaxAnalyses><objsur guid="00000000-0000-0000-0000-000000003009" t="o" /></MorphoSyntaxAnalyses>
              </rt>
              <rt class="MoStemMsa" guid="00000000-0000-0000-0000-000000003009">
                <ProdRestrict><objsur guid="00000000-0000-0000-0000-000000000103" t="r" /></ProdRestrict>
              </rt>

              <!-- 10. Affix MSA -> not a stub -->
              <rt class="LexEntry" guid="00000000-0000-0000-0000-000000001010">
                <MorphoSyntaxAnalyses><objsur guid="00000000-0000-0000-0000-000000003010" t="o" /></MorphoSyntaxAnalyses>
              </rt>
              <rt class="MoInflAffMsa" guid="00000000-0000-0000-0000-000000003010" />

              <!-- 11. Variant reference (RefType 0) with bare MSA -> not a stub -->
              <rt class="LexEntry" guid="00000000-0000-0000-0000-000000001011">
                <MorphoSyntaxAnalyses><objsur guid="00000000-0000-0000-0000-000000003011" t="o" /></MorphoSyntaxAnalyses>
                <EntryRefs><objsur guid="00000000-0000-0000-0000-000000005011" t="o" /></EntryRefs>
              </rt>
              <rt class="MoStemMsa" guid="00000000-0000-0000-0000-000000003011" />
              <rt class="LexEntryRef" guid="00000000-0000-0000-0000-000000005011">
                <RefType val="0" />
                <ComponentLexemes><objsur guid="00000000-0000-0000-0000-000000001003" t="r" /></ComponentLexemes>
              </rt>

              <!-- 12. Complex-form reference (RefType 1) with components -> not a stub -->
              <rt class="LexEntry" guid="00000000-0000-0000-0000-000000001012">
                <MorphoSyntaxAnalyses><objsur guid="00000000-0000-0000-0000-000000003012" t="o" /></MorphoSyntaxAnalyses>
                <EntryRefs><objsur guid="00000000-0000-0000-0000-000000005012" t="o" /></EntryRefs>
              </rt>
              <rt class="MoStemMsa" guid="00000000-0000-0000-0000-000000003012" />
              <rt class="LexEntryRef" guid="00000000-0000-0000-0000-000000005012">
                <RefType val="1" />
                <ComponentLexemes><objsur guid="00000000-0000-0000-0000-000000001003" t="r" /></ComponentLexemes>
              </rt>
            </languageproject>
            """, new UTF8Encoding(false));

        var byMsa = FwdataLexicon.Read(path, withForms: false).Analyses.ToDictionary(row => row.Msa, StringComparer.OrdinalIgnoreCase);
        Assert.True(byMsa["00000000-0000-0000-0000-000000003001"].IsStub);
        Assert.True(byMsa["00000000-0000-0000-0000-000000003002"].IsStub);
        for (var i = 3; i <= 12; i++)
            Assert.False(byMsa[$"00000000-0000-0000-0000-0000000030{i:00}"].IsStub, $"Expected MSA 30{i:00} to be non-stub.");
    }

    [Fact]
    public void EndToEndNoParseFiltersGroupsAndWritesStubOnlyIncludingNoStubProjects()
    {
        using var fixture = new OverviewMeasuresFixture(_root, new Dictionary<string, int> { ["seed"] = 1 }, setDefaultSelection: false);
        var wordsPath = Path.Combine(_root, "corpus.tsv");
        File.WriteAllLines(wordsPath,
        [
            "stubonly\t40",
            "twostubs\t25",
            "mixed\t18",
            "realword\t12",
            "unparsed\t9",
        ], new UTF8Encoding(false));
        var grammarPath = Path.Combine(_root, "g.txt");
        File.WriteAllText(grammarPath, "grammar");

        RecordAssessment(fixture,
        [
            WordWith("stubonly", [(StubAForm, StubAMsa), (InflForm, InflMsa)]),
            WordWith("twostubs", [(StubAForm, StubAMsa)], [(StubBForm, StubBMsa)]),
            WordWith("mixed", [(StubAForm, StubAMsa)], [(RealForm, RealMsa)]),
            WordWith("realword", [(RealForm, RealMsa), (InflForm, InflMsa)]),
            Unparsed("unparsed"),
        ]);

        var catalogWithStubs = MorphCatalog.From(
        [
            new LexiconAnalysis(StubAMsa, StubAEntry, MorphKinds.Stem, "stuba", "stem", [], IsStub: true),
            new LexiconAnalysis(StubBMsa, StubBEntry, MorphKinds.Stem, "stubb", "stem", [], IsStub: true),
            new LexiconAnalysis(RealMsa, RealEntry, MorphKinds.Stem, "real", "stem",
                [new LexiconSense("s1", new Dictionary<string, string?> { ["en"] = "real" })], IsStub: false),
            new LexiconAnalysis(InflMsa, InflEntry, MorphKinds.Inflectional, "-o", "suffix",
                [new LexiconSense("s2", new Dictionary<string, string?> { ["en"] = "PL" })], IsStub: false),
        ], "en");

        var builder = new ZeroCallBuilder();
        var request = new SubjectQueryRequest(
            fixture.FwDataPath, "words",
            At: "file:" + grammarPath,
            Where: "stub-only is true",
            Select: "form,tokens,stub-only,parse.state",
            In: "file:" + wordsPath,
            MaxWords: "all",
            NoParse: true);

        CommandOutcome<JsonObject> Run(SubjectQueryRequest req, MorphCatalog catalog, SubjectOut? output = null) =>
            WordsSubject.Run(req, output, TestActors.Person, default,
                forms => CorpusQueryCommand.Forms(forms with { At = null, GrammarPath = grammarPath },
                    TestActors.Person, null, default, builder, CacheRoot, catalog: catalog),
                WordsStore.Project);

        var stubOnly = Run(request, catalogWithStubs);
        Assert.True(stubOnly.Succeeded, stubOnly.Refusal?.Message);
        Assert.Equal(0, builder.Builds);
        var rows = stubOnly.Value!["rows"]!.AsArray();
        Assert.Equal(["stubonly", "twostubs"], rows.Select(r => (string)r!["form"]!));
        Assert.Equal([40L, 25L], rows.Select(r => (long)r!["tokens"]!));
        Assert.All(rows, r => Assert.Equal("true", (string)r!["stubOnly"]!));

        // mixed, realword, and unparsed all classify as false.
        var nonStub = Run(request with { Where = "stub-only is false" }, catalogWithStubs);
        Assert.True(nonStub.Succeeded, nonStub.Refusal?.Message);
        Assert.Equal(["mixed", "realword", "unparsed"], nonStub.Value!["rows"]!.AsArray().Select(r => (string)r!["form"]!));

        // --group stub-only reports types and tokens at stake.
        var grouped = Run(request with { Where = null, Select = null, Group = "stub-only" }, catalogWithStubs);
        Assert.True(grouped.Succeeded, grouped.Refusal?.Message);
        var groups = grouped.Value!["groups"]!.AsArray().ToDictionary(g => (string)g!["stubOnly"]!, g => ((int)g!["types"]!, (long)g!["tokens"]!));
        Assert.Equal((2, 65L), groups["true"]);
        Assert.Equal((3, 39L), groups["false"]);

        // --out TSV and JSONL include stubOnly / stub-only.
        var tsvOut = Path.Combine(_root, "stub-out.tsv");
        var jsonlOut = Path.Combine(_root, "stub-out.jsonl");
        Assert.True(Run(request, catalogWithStubs, new SubjectOut(tsvOut, "tsv", true)).Succeeded);
        Assert.True(Run(request, catalogWithStubs, new SubjectOut(jsonlOut, "jsonl", true)).Succeeded);
        var tsvLines = File.ReadAllLines(tsvOut);
        Assert.Equal("form\ttokens\tstubOnly\tparseState", tsvLines[0]);
        Assert.Equal("stubonly\t40\ttrue\tparsed", tsvLines[1]);
        Assert.Equal("twostubs\t25\ttrue\tparsed", tsvLines[2]);
        var jsonlLines = File.ReadAllLines(jsonlOut).Select(l => JsonNode.Parse(l)!.AsObject()).ToArray();
        Assert.Equal("header", (string)jsonlLines[0]["type"]!);
        Assert.Equal("true", (string)jsonlLines[1]["stubOnly"]!);

        // Project with no stubs returns 0 stub-only rows and false on every row.
        var catalogNoStubs = MorphCatalog.From(
        [
            new LexiconAnalysis(StubAMsa, StubAEntry, MorphKinds.Stem, "stuba", "stem",
                [new LexiconSense("sa", new Dictionary<string, string?> { ["en"] = "realA" })], IsStub: false),
            new LexiconAnalysis(StubBMsa, StubBEntry, MorphKinds.Stem, "stubb", "stem",
                [new LexiconSense("sb", new Dictionary<string, string?> { ["en"] = "realB" })], IsStub: false),
            new LexiconAnalysis(RealMsa, RealEntry, MorphKinds.Stem, "real", "stem",
                [new LexiconSense("s1", new Dictionary<string, string?> { ["en"] = "real" })], IsStub: false),
            new LexiconAnalysis(InflMsa, InflEntry, MorphKinds.Inflectional, "-o", "suffix",
                [new LexiconSense("s2", new Dictionary<string, string?> { ["en"] = "PL" })], IsStub: false),
        ], "en");
        var none = Run(request, catalogNoStubs);
        Assert.True(none.Succeeded, none.Refusal?.Message);
        Assert.Empty(none.Value!["rows"]!.AsArray());
        var allNoStubs = Run(request with { Where = null }, catalogNoStubs);
        Assert.True(allNoStubs.Succeeded, allNoStubs.Refusal?.Message);
        Assert.All(allNoStubs.Value!["rows"]!.AsArray(), r => Assert.Equal("false", (string)r!["stubOnly"]!));

        // Invalid boolean literal is rejected.
        var invalid = Run(request with { Where = "stub-only is maybe" }, catalogWithStubs);
        Assert.False(invalid.Succeeded);
        Assert.Equal(0, builder.Builds);
    }

    private sealed class ZeroCallBuilder : IRealizesIndexBuilder
    {
        public int Builds { get; private set; }
        public string Identity => "sha256:" + ParserDigest[(ParserDigest.IndexOf(':') + 1)..];
        public PreparedGrammar Prepare(string grammarPath, string cacheRoot, CancellationToken cancellationToken) =>
            new(GrammarDigest, grammarPath, null);
        public string? ParserKeyFor(string grammarPath) => ParserDigest;
        public ParseLimitsUsed? Limits => new(ParserWorkLimit.Default, 5_000, "test");
        public long? TimeNetMs => 5_000;
        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            Builds++;
            throw new InvalidOperationException("panGloss batch must not be called under --no-parse");
        }
    }

    private static AssessedWord WordWith(string word, params (string Form, string Msa)[][] readings) =>
        new(word, WordOutcome.Analysed.ToStoredOutcome(), [], 5)
        {
            ParserWork = 10,
            IsIncomplete = false,
            Morphology = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, word, 0, Capped: false, TimedOut: false, InvalidShape: false,
                [.. readings.Select(r => new ParseAnalysis([.. r.Select(m => new ParseMorph(m.Form, m.Msa, null, null))]))], [])
            {
                SchemaVersion = ParseMorphEvidence.SchemaVersion,
            },
        };

    private static AssessedWord Unparsed(string word) =>
        new(word, WordOutcome.NoAnalysis.ToStoredOutcome(), [], 5)
        {
            ParserWork = 10,
            IsIncomplete = false,
            Morphology = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, word, 0, Capped: false, TimedOut: false, InvalidShape: false, [], [])
            {
                SchemaVersion = ParseMorphEvidence.SchemaVersion,
            },
        };

    private static void RecordAssessment(OverviewMeasuresFixture fixture, AssessedWord[] words)
    {
        var id = "assess-" + Guid.NewGuid().ToString("N")[..8];
        var work = ParserWorkLimit.Default;
        var selected = words.Select(w => w.Word).ToArray();
        var scope = ScopeCodec.Write(new StoredScope.Trial("words", selected, [AssessmentKind.Coverage], null, work));
        var evidence = new BatchInvocationEvidence(id, null, "sha256:src", ParserDigest, null, "sha256:words", null,
            "sha256:tsv", null, "sha256:err", null, work, 1)
        {
            GrammarDigest = GrammarDigest,
            GrammarDigestSemantics = PanGlossInterfaceVersions.GrammarDigestSemantics,
        };
        new AssessmentRepository(fixture.Database).Record(new NewAssessmentRecord(id, null, null, "pangloss",
            AssessmentKinds.Coverage, scope, "sha256:scope",
            new AssessmentSubject.Words(Selection.Create("run", selected), "whitespace", "1"),
            JsonSerializer.Serialize(fixture.Token, MotifJson.CreateOptions()), "sha256:out", "sha256:sem",
            "sha256:gram", "fp", "pipe", 0, new AssessmentRecordMaterial.Words(words, evidence), "2026-09-25T10:00:00Z"));
    }
}
