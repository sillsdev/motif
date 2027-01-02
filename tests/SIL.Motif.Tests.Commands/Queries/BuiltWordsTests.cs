using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Dispositions;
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

namespace SIL.Motif.Tests.Commands;

/// <summary>Unit, lexicon, dictionary-file, and zero-parse end-to-end tests for <c>#2935</c>.</summary>
[Collection("Environment")]
public sealed class BuiltWordsTests : IDisposable
{
    private const string Stem1Form = "00000000-0000-0000-0000-0000000010a1";
    private const string Stem1Msa = "00000000-0000-0000-0000-0000000010b1";
    private const string Stem1Entry = "00000000-0000-0000-0000-0000000010e1";
    private const string Stem2Form = "00000000-0000-0000-0000-0000000010a2";
    private const string Stem2Msa = "00000000-0000-0000-0000-0000000010b2";
    private const string Stem2Entry = "00000000-0000-0000-0000-0000000010e2";
    private const string DerivForm = "00000000-0000-0000-0000-0000000010a3";
    private const string DerivMsa = "00000000-0000-0000-0000-0000000010b3";
    private const string DerivEntry = "00000000-0000-0000-0000-0000000010e3";
    private const string InflForm = "00000000-0000-0000-0000-0000000010a4";
    private const string InflMsa = "00000000-0000-0000-0000-0000000010b4";
    private const string InflEntry = "00000000-0000-0000-0000-0000000010e4";
    private const string UnknownMsa = "abcdef12-0000-0000-0000-0000000010ff";
    private const string GrammarDigest = "sha256:3333333333333333333333333333333333333333333333333333333333333333";
    private const string ParserDigest = "sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";

    private readonly string _root = MachineScope.Scratch("SIL.Motif.BuiltWordsTests", Guid.NewGuid().ToString("N"));
    private string CacheRoot => Path.Combine(_root, "cache");

    public BuiltWordsTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static ReadingMorph Morph(string msa, string? kind, string? gloss = null, string? headword = null, string? listedForm = null, string text = "") =>
        new(msa, msa, text, new MorphPlace.Unplaced("morph_spans_absent"),
            Lexicon: kind is null && gloss is null && headword is null ? null
                : new MorphLexicon(true, msa, headword, kind, null,
                    Senses: gloss is null ? [] : [new LexiconSense(msa + "-s", new Dictionary<string, string?> { ["en"] = gloss })],
                    GlossWritingSystem: "en"),
            ListedForm: listedForm);

    private static WordReadings ReadingsOf(string state, params WordReading[] readings) => new(state, readings);

    [Fact]
    public void BuiltReadingsClassifiesCompoundDerivedMixedAndExcludesUnbuiltOrUnknown()
    {
        Assert.False(ReadingColumns.RequiresSpans(ReadingColumns.Built));
        Assert.False(ReadingColumns.RequiresSpans(ReadingColumns.PartsGloss));
        Assert.True(ReadingColumns.IsColumn(ReadingColumns.Built));
        Assert.True(ReadingColumns.IsColumn(ReadingColumns.PartsGloss));

        var compound = new WordReading([Morph(Stem1Msa, MorphKinds.Stem, "sun"), Morph(Stem2Msa, MorphKinds.Stem, "flower"), Morph(InflMsa, MorphKinds.Inflectional, "PL")]);
        var derived = new WordReading([Morph(Stem1Msa, MorphKinds.Stem, "write"), Morph(DerivMsa, MorphKinds.Derivational, "NMZ"), Morph(InflMsa, MorphKinds.Inflectional, "SG")]);
        var compoundAndDerived = new WordReading([Morph(Stem1Msa, MorphKinds.Stem, "sun"), Morph(Stem2Msa, MorphKinds.Stem, "shine"), Morph(DerivMsa, MorphKinds.Derivational, "NMZ")]);
        var plain = new WordReading([Morph(Stem1Msa, MorphKinds.Stem, "cat"), Morph(InflMsa, MorphKinds.Inflectional, "PL")]);
        var unknown = new WordReading([Morph(Stem1Msa, MorphKinds.Stem, "cat"), Morph(UnknownMsa, null)]);

        Assert.Equal(BuiltKinds.Compound, BuiltReadings.Classify(ReadingsOf(ReadingStates.Parsed, compound)));
        Assert.Equal(BuiltKinds.Derived, BuiltReadings.Classify(ReadingsOf(ReadingStates.Parsed, derived)));
        Assert.Equal(BuiltKinds.Mixed, BuiltReadings.Classify(ReadingsOf(ReadingStates.Parsed, compoundAndDerived)));
        Assert.Equal(BuiltKinds.Mixed, BuiltReadings.Classify(ReadingsOf(ReadingStates.Parsed, compound, derived)));

        // Mixed built + whole-stem reading is excluded.
        Assert.Null(BuiltReadings.Classify(ReadingsOf(ReadingStates.Parsed, derived, plain)));
        // Plain stem + inflection only, zero readings, unknown MSA, or empty morph list -> null.
        Assert.Null(BuiltReadings.Classify(ReadingsOf(ReadingStates.Parsed, plain)));
        Assert.Null(BuiltReadings.Classify(ReadingsOf(ReadingStates.None)));
        Assert.Null(BuiltReadings.Classify(ReadingsOf(ReadingStates.Unsegmentable)));
        Assert.Null(BuiltReadings.Classify(ReadingsOf(ReadingStates.Failed)));
        Assert.Null(BuiltReadings.Classify(ReadingsOf(ReadingStates.NotParsed)));
        Assert.Null(BuiltReadings.Classify(ReadingsOf(ReadingStates.Parsed, unknown)));
        Assert.Null(BuiltReadings.Classify(ReadingsOf(ReadingStates.Parsed, new WordReading([]))));
        Assert.Null(BuiltReadings.Classify(null));
    }

    [Fact]
    public void PartsGlossesUsesSpanFreeFallbackChainDeduplicatesAndPreservesDistinctReadings()
    {
        var gloss = Morph(Stem1Msa, MorphKinds.Stem, gloss: "recognize", headword: "tambua", listedForm: "tambu", text: "SHOULD-NOT-BE-READ");
        var headword = Morph(Stem2Msa, MorphKinds.Stem, gloss: null, headword: "kitu", listedForm: "kit");
        var listed = Morph(DerivMsa, MorphKinds.Derivational, gloss: null, headword: null, listedForm: "-ish");
        var shortId = Morph(UnknownMsa, null, gloss: null, headword: null, listedForm: null);

        var r1 = new WordReading([gloss, headword]);
        var r2 = new WordReading([gloss, headword]);
        var r3 = new WordReading([listed, shortId]);

        var result = BuiltReadings.PartsGlosses(ReadingsOf(ReadingStates.Parsed, r1, r2, r3));
        Assert.Equal(["recognize + kitu", "-ish + abcdef12"], result);
        Assert.Empty(BuiltReadings.PartsGlosses(null));
        Assert.Empty(BuiltReadings.PartsGlosses(ReadingsOf(ReadingStates.None)));
    }

    [Fact]
    public void FwdataLexiconWholeEntryFormsHandlesAbstractAlternatesAffixesAndHomographDigits()
    {
        var fwdata = Path.Combine(_root, "lexicon.fwdata");
        File.WriteAllText(fwdata, """
            <?xml version="1.0" encoding="utf-8"?>
            <languageproject version="7000072">
              <rt class="LangProject" guid="11111111-1111-1111-1111-111111111111">
                <CurVernWss><Uni>is</Uni></CurVernWss>
                <CurAnalysisWss><Uni>en</Uni></CurAnalysisWss>
              </rt>
              <rt class="MoStemAllomorph" guid="22222222-0000-0000-0000-000000000001">
                <Form><AUni ws="is">sol</AUni></Form>
                <IsAbstract val="false"/>
              </rt>
              <rt class="MoStemAllomorph" guid="22222222-0000-0000-0000-000000000002">
                <Form><AUni ws="is">solalt</AUni></Form>
              </rt>
              <rt class="MoStemAllomorph" guid="22222222-0000-0000-0000-000000000003">
                <Form><AUni ws="is">vinsæll</AUni></Form>
                <IsAbstract val="true"/>
              </rt>
              <rt class="MoAffixAllomorph" guid="22222222-0000-0000-0000-000000000004">
                <Form><AUni ws="is">a</AUni></Form>
              </rt>
              <rt class="MoAffixProcess" guid="22222222-0000-0000-0000-000000000005">
                <Form><AUni ws="is">b</AUni></Form>
              </rt>
              <rt class="MoStemAllomorph" guid="22222222-0000-0000-0000-000000000006">
                <Form><AUni ws="is">May</AUni></Form>
              </rt>
              <rt class="MoStemAllomorph" guid="22222222-0000-0000-0000-000000000007">
                <Form><AUni ws="is">café</AUni></Form>
              </rt>
              <rt class="LexEntry" guid="33333333-0000-0000-0000-000000000001">
                <CitationForm><AUni ws="is">solcit</AUni></CitationForm>
                <HomographNumber val="2"/>
                <LexemeForm><objsur guid="22222222-0000-0000-0000-000000000001" t="o"/></LexemeForm>
                <AlternateForms>
                  <objsur guid="22222222-0000-0000-0000-000000000002" t="o"/>
                  <objsur guid="22222222-0000-0000-0000-000000000004" t="o"/>
                </AlternateForms>
              </rt>
              <rt class="LexEntry" guid="33333333-0000-0000-0000-000000000002">
                <LexemeForm><objsur guid="22222222-0000-0000-0000-000000000003" t="o"/></LexemeForm>
              </rt>
              <rt class="LexEntry" guid="33333333-0000-0000-0000-000000000003">
                <LexemeForm><objsur guid="22222222-0000-0000-0000-000000000004" t="o"/></LexemeForm>
              </rt>
              <rt class="LexEntry" guid="33333333-0000-0000-0000-000000000004">
                <LexemeForm><objsur guid="22222222-0000-0000-0000-000000000005" t="o"/></LexemeForm>
              </rt>
              <rt class="LexEntry" guid="33333333-0000-0000-0000-000000000005">
                <LexemeForm><objsur guid="22222222-0000-0000-0000-000000000006" t="o"/></LexemeForm>
              </rt>
              <rt class="LexEntry" guid="33333333-0000-0000-0000-000000000006">
                <LexemeForm><objsur guid="22222222-0000-0000-0000-000000000007" t="o"/></LexemeForm>
              </rt>
            </languageproject>
            """, new UTF8Encoding(false));

        var catalog = MorphCatalog.FromFwdata(fwdata, withForms: false);
        Assert.True(catalog.HasWholeEntry("sol"));
        Assert.True(catalog.HasWholeEntry("solcit"));
        Assert.False(catalog.HasWholeEntry("solcit2"));
        Assert.True(catalog.HasWholeEntry("solalt"));
        Assert.True(catalog.HasWholeEntry("vinsæll"));
        Assert.False(catalog.HasWholeEntry("a"));
        Assert.False(catalog.HasWholeEntry("b"));
        Assert.True(catalog.HasWholeEntry("May"));
        Assert.False(catalog.HasWholeEntry("may"));
        Assert.True(catalog.HasWholeEntry("cafe\u0301"));
    }

    [Fact]
    public void DictionaryFileReadsTsvAndJsonlAndRefusesInvalidFiles()
    {
        var tsv = Path.Combine(_root, "dict.tsv");
        File.WriteAllText(tsv, "# comment\nheadword\tmeaning\n\ncafe\u0301\tcoffee\tPOS\ncaf\u00e9\tcafe\ncaf\u00e9\tcoffee\nvinsæll\tpopular\nMay\tmonth\n", new UTF8Encoding(false));
        var loadedTsv = DictionaryFile.Read(tsv);
        Assert.Equal(3, loadedTsv.Count);
        Assert.Equal("coffee; cafe", loadedTsv.Lookup("café", null));
        Assert.Equal("popular", loadedTsv.Lookup("Vinsæll", s => s.ToLowerInvariant()));
        Assert.Null(loadedTsv.Lookup("may", s => s.ToLowerInvariant()));
        Assert.Equal("month", loadedTsv.Lookup("May", s => s.ToLowerInvariant()));

        var jsonl = Path.Combine(_root, "dict.jsonl");
        File.WriteAllText(jsonl, "{\"headword\":\"sunflower\",\"meaning\":\"helianthus\"}\n\n{\"headword\":\"sunflower\",\"meaning\":\"flower\"}\n", new UTF8Encoding(false));
        var loadedJsonl = DictionaryFile.Read(jsonl);
        Assert.Equal("helianthus; flower", loadedJsonl.Lookup("sunflower", null));

        var badJsonl = Path.Combine(_root, "bad.jsonl");
        File.WriteAllText(badJsonl, "{\"headword\":\"ok\",\"meaning\":\"fine\"}\nnot-json\n", new UTF8Encoding(false));
        var badErr = Assert.Throws<QueryRefusalException>(() => DictionaryFile.Read(badJsonl));
        Assert.Equal(RefusalCodes.QueryDictionaryInvalid, badErr.Refusal.Code);
        Assert.Equal("2", badErr.Refusal.Facts!["line"]);
        Assert.True(badErr.Refusal.Facts.ContainsKey("next"));

        var empty = Path.Combine(_root, "empty.tsv");
        File.WriteAllText(empty, "# only comments\nheadword\tmeaning\n", new UTF8Encoding(false));
        Assert.Equal(RefusalCodes.QueryDictionaryInvalid, Assert.Throws<QueryRefusalException>(() => DictionaryFile.Read(empty)).Refusal.Code);

        Assert.Equal(RefusalCodes.QueryDictionaryInvalid, Assert.Throws<QueryRefusalException>(() => DictionaryFile.Read(Path.Combine(_root, "missing.tsv"))).Refusal.Code);

        var badUtf8 = Path.Combine(_root, "bad-utf8.tsv");
        File.WriteAllBytes(badUtf8, [0x61, 0x09, 0xFF, 0xFE, 0x0A]);
        Assert.Equal(RefusalCodes.QueryDictionaryInvalid, Assert.Throws<QueryRefusalException>(() => DictionaryFile.Read(badUtf8)).Refusal.Code);
    }

    [Fact]
    public void DictionaryFileControlCharsAreNeutralizedInTsvAndAgentGuardRefusesOutsideRoots()
    {
        var outside = Path.Combine(MachineScope.TempRoot, "motif-outside-" + Guid.NewGuid().ToString("N") + ".tsv");
        try
        {
            var project = Path.Combine(_root, "proj", "p.fwdata");
            Directory.CreateDirectory(Path.GetDirectoryName(project)!);
            var refused = SubjectQueryCommand.Run(
                new SubjectQueryRequest(project, "words", In: "corpus:x.tsv", Dictionary: outside), TestActors.Mcp);
            Assert.False(refused.Succeeded);
            Assert.Equal("dictionary", refused.Refusal!.Facts!["argument"]);

            // Control chars in JSONL meaning are neutralized in TSV output; NFD meaning is emitted in NFC.
            var corpus = Path.Combine(_root, "ctrl-corpus.tsv");
            File.WriteAllText(corpus, "alpha\t3\n", new UTF8Encoding(false));
            var jsonl = Path.Combine(_root, "ctrl-dict.jsonl");
            File.WriteAllText(jsonl, "{\"headword\":\"alpha\",\"meaning\":\"line1\\tcol2\\nline2\\rcafe\\u0301\"}\n", new UTF8Encoding(false));
            var tsvOut = Path.Combine(_root, "ctrl-out.tsv");
            var written = SubjectQueryCommand.Run(
                new SubjectQueryRequest(null, "words", In: "file:" + corpus, Select: "form,dictionary-meaning",
                    Dictionary: jsonl, Out: tsvOut, Format: "tsv", Force: true),
                TestActors.Person);
            Assert.True(written.Succeeded, written.Refusal?.Message);
            var lines = File.ReadAllLines(tsvOut);
            Assert.Equal(2, lines.Length);
            Assert.Equal("alpha\tline1 col2 line2 caf\u00e9", lines[1]);
        }
        finally
        {
            if (File.Exists(outside)) File.Delete(outside);
        }
    }

    [Fact]
    public void QueryWordsRefusesInvalidDictionaryAndWholeEntryCombinations()
    {
        var corpus = Path.Combine(_root, "w.tsv");
        File.WriteAllText(corpus, "alpha\t5\n");
        var dict = Path.Combine(_root, "d.tsv");
        File.WriteAllText(dict, "alpha\tfirst\n");

        // --dictionary on non-words subject
        Assert.Equal("dictionary", SubjectQueryCommand.Run(new SubjectQueryRequest("p.fwdata", "entries", Dictionary: dict), TestActors.Person).Refusal!.Facts!["argument"]);
        // --dictionary blank
        Assert.Equal("dictionary", SubjectQueryCommand.Run(new SubjectQueryRequest("p.fwdata", "words", In: "file:" + corpus, Dictionary: "  "), TestActors.Person).Refusal!.Facts!["argument"]);
        // --dictionary with --pair
        Assert.Equal("dictionary", SubjectQueryCommand.Run(new SubjectQueryRequest(null, "words", In: "file:" + corpus, Pair: "suffix", Dictionary: dict), TestActors.Person).Refusal!.Facts!["argument"]);
        // --dictionary with draft:/retire:
        Assert.Equal("dictionary", SubjectQueryCommand.Run(new SubjectQueryRequest("p.fwdata", "words", At: "draft:d", In: "file:" + corpus, Dictionary: dict), TestActors.Person).Refusal!.Facts!["argument"]);
        Assert.Equal("dictionary", SubjectQueryCommand.Run(new SubjectQueryRequest("p.fwdata", "words", At: "retire:" + Stem1Msa, In: "file:" + corpus, Dictionary: dict), TestActors.Person).Refusal!.Facts!["argument"]);
        // dictionary-meaning without --dictionary
        Assert.Equal("dictionary", SubjectQueryCommand.Run(new SubjectQueryRequest(null, "words", In: "file:" + corpus, Select: "form,dictionary-meaning"), TestActors.Person).Refusal!.Facts!["argument"]);
        // whole-entry without project or .fwdata --at
        var noProject = SubjectQueryCommand.Run(new SubjectQueryRequest(null, "words", In: "file:" + corpus, Where: "whole-entry is false"), TestActors.Person);
        Assert.False(noProject.Succeeded);
        // invalid built / whole-entry literals
        var grammar = Path.Combine(_root, "g.txt");
        File.WriteAllText(grammar, "g");
        Assert.False(SubjectQueryCommand.Run(new SubjectQueryRequest("p.fwdata", "words", At: "file:" + grammar, In: "file:" + corpus, Where: "built is bogus"), TestActors.Person).Succeeded);
        Assert.False(SubjectQueryCommand.Run(new SubjectQueryRequest("p.fwdata", "words", At: "file:" + grammar, In: "file:" + corpus, Where: "whole-entry is maybe"), TestActors.Person).Succeeded);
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

    private static AssessedWord WordWith(string word, bool capped, params (string Form, string Msa)[][] readings) =>
        new(word, (capped ? WordOutcome.Capped : WordOutcome.Analysed).ToStoredOutcome(), [], 5)
        {
            ParserWork = capped ? 100 : 10,
            IsIncomplete = capped,
            Morphology = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, word, 0, Capped: capped, TimedOut: false, InvalidShape: false,
                [.. readings.Select(r => new ParseAnalysis([.. r.Select(m => new ParseMorph(m.Form, m.Msa, null, null))]))], [])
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

    [Fact]
    public void EndToEndNoParseHydratesSpanlessAssessmentSupportsWholeEntryDictionaryGroupingAndOutParity()
    {
        using var fixture = new OverviewMeasuresFixture(_root, new Dictionary<string, int> { ["seed"] = 1 }, setDefaultSelection: false);
        var wordsPath = Path.Combine(_root, "corpus.tsv");
        File.WriteAllLines(wordsPath,
        [
            "kitambulisho\t42",
            "sunflower\t25",
            "vinsæll\t18",
            "cappedcomp\t15",
            "disposedw\t12",
            "cat\t10",
            "Vinsæll\t9",
        ], new UTF8Encoding(false));
        var grammarPath = Path.Combine(_root, "g.txt");
        File.WriteAllText(grammarPath, "grammar");
        var dictPath = Path.Combine(_root, "headwords.tsv");
        File.WriteAllText(dictPath, "headword\tmeaning\nkitambulisho\tidentity card\nsunflower\tgiant\tflower\n", new UTF8Encoding(false));

        RecordAssessment(fixture,
        [
            WordWith("kitambulisho", capped: false, [(Stem1Form, Stem1Msa), (DerivForm, DerivMsa), (InflForm, InflMsa)]),
            WordWith("sunflower", capped: false, [(Stem1Form, Stem1Msa), (Stem2Form, Stem2Msa)]),
            WordWith("vinsæll", capped: false, [(Stem1Form, Stem1Msa), (DerivForm, DerivMsa)]),
            WordWith("Vinsæll", capped: false, [(Stem1Form, Stem1Msa), (DerivForm, DerivMsa)]),
            WordWith("cappedcomp", capped: true, [(Stem1Form, Stem1Msa), (Stem2Form, Stem2Msa)]),
            WordWith("disposedw", capped: false, [(Stem1Form, Stem1Msa), (DerivForm, DerivMsa)]),
            WordWith("cat", capped: false, [(Stem1Form, Stem1Msa), (InflForm, InflMsa)]),
        ]);

        var catalog = MorphCatalog.From(
        [
            new LexiconAnalysis(Stem1Msa, Stem1Entry, MorphKinds.Stem, "tambua", "stem",
                [new LexiconSense("s1", new Dictionary<string, string?> { ["en"] = "recognize" })]),
            new LexiconAnalysis(Stem2Msa, Stem2Entry, MorphKinds.Stem, "ua", "stem",
                [new LexiconSense("s2", new Dictionary<string, string?> { ["en"] = "flower" })]),
            new LexiconAnalysis(DerivMsa, DerivEntry, MorphKinds.Derivational, "-isha", "suffix",
                [new LexiconSense("s3", new Dictionary<string, string?> { ["en"] = "NMZ" })]),
            new LexiconAnalysis(InflMsa, InflEntry, MorphKinds.Inflectional, "-o", "suffix",
                [new LexiconSense("s4", new Dictionary<string, string?> { ["en"] = "CL7" })]),
        ], "en").WithWholeEntries(["vinsæll"]);

        var dispositions = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [WordTypeKey.Of("disposedw")] = "other-language",
        };
        var store = WordsStore.Project with
        {
            Dispositions = _ => CommandOutcome<IReadOnlyDictionary<string, string>>.Success(dispositions),
        };
        var builder = new ZeroCallBuilder();

        var request = new SubjectQueryRequest(
            fixture.FwDataPath, "words",
            At: "file:" + grammarPath,
            Where: "built exists and whole-entry is false and disposition missing",
            Select: "form,tokens,built,parts-gloss,dictionary-meaning,parse.state",
            In: "file:" + wordsPath,
            MaxWords: "all",
            NoParse: true,
            Dictionary: dictPath);

        var outcome = WordsSubject.Run(request, null, TestActors.Person, default,
            forms => CorpusQueryCommand.Forms(forms with { At = null, GrammarPath = grammarPath },
                TestActors.Person, null, default, builder, CacheRoot, catalog: catalog), store);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);
        Assert.Equal(0, builder.Builds);
        // Nothing written into *.v11.gz cache.
        if (Directory.Exists(CacheRoot))
            Assert.Empty(Directory.GetFiles(CacheRoot, "*.gz", SearchOption.AllDirectories));

        var rows = outcome.Value!["rows"]!.AsArray();
        Assert.Equal(["kitambulisho", "sunflower", "cappedcomp"], rows.Select(r => (string)r!["form"]!));
        Assert.Equal([42L, 25L, 15L], rows.Select(r => (long)r!["tokens"]!));
        Assert.Equal("derived", (string)rows[0]!["built"]!);
        Assert.Equal(["recognize + NMZ + CL7"], rows[0]!["partsGloss"]!.AsArray().Select(n => (string)n!));
        Assert.Equal("identity card", (string)rows[0]!["dictionaryMeaning"]!);
        Assert.Equal("compound", (string)rows[1]!["built"]!);
        Assert.Equal("giant", (string)rows[1]!["dictionaryMeaning"]!);
        Assert.Equal("capped", (string)rows[2]!["parseState"]!);
        Assert.Null(rows[2]!["dictionaryMeaning"]);
        Assert.False((bool)outcome.Value!["readingsInfo"]!["complete"]!);

        // Filtering to parse.state is parsed drops the capped word.
        var parsedOnly = WordsSubject.Run(
            request with { Where = "built exists and whole-entry is false and disposition missing and parse.state is parsed" },
            null, TestActors.Person, default,
            forms => CorpusQueryCommand.Forms(forms with { At = null, GrammarPath = grammarPath },
                TestActors.Person, null, default, builder, CacheRoot, catalog: catalog), store);
        Assert.True(parsedOnly.Succeeded, parsedOnly.Refusal?.Message);
        Assert.Equal(["kitambulisho", "sunflower"], parsedOnly.Value!["rows"]!.AsArray().Select(r => (string)r!["form"]!));

        // --group built counts accurately.
        var grouped = WordsSubject.Run(
            request with { Select = null, Group = "built" },
            null, TestActors.Person, default,
            forms => CorpusQueryCommand.Forms(forms with { At = null, GrammarPath = grammarPath },
                TestActors.Person, null, default, builder, CacheRoot, catalog: catalog), store);
        Assert.True(grouped.Succeeded, grouped.Refusal?.Message);
        var groups = grouped.Value!["groups"]!.AsArray().ToDictionary(g => (string)g!["built"]!, g => (int)g!["types"]!);
        Assert.Equal(2, groups[BuiltKinds.Compound]);
        Assert.Equal(1, groups[BuiltKinds.Derived]);

        // --out TSV and JSONL parity.
        var tsvOut = Path.Combine(_root, "out.tsv");
        var jsonlOut = Path.Combine(_root, "out.jsonl");
        Assert.True(WordsSubject.Run(request, new SubjectOut(tsvOut, "tsv", true), TestActors.Person, default,
            forms => CorpusQueryCommand.Forms(forms with { At = null, GrammarPath = grammarPath },
                TestActors.Person, null, default, builder, CacheRoot, catalog: catalog), store).Succeeded);
        Assert.True(WordsSubject.Run(request, new SubjectOut(jsonlOut, "jsonl", true), TestActors.Person, default,
            forms => CorpusQueryCommand.Forms(forms with { At = null, GrammarPath = grammarPath },
                TestActors.Person, null, default, builder, CacheRoot, catalog: catalog), store).Succeeded);

        var tsvLines = File.ReadAllLines(tsvOut);
        Assert.Equal("form\ttokens\tbuilt\tpartsGloss\tdictionaryMeaning\tparseState", tsvLines[0]);
        Assert.Equal("kitambulisho\t42\tderived\trecognize + NMZ + CL7\tidentity card\tparsed", tsvLines[1]);
        Assert.Equal("cappedcomp\t15\tcompound\trecognize + flower\t\tcapped", tsvLines[3]);

        var jsonlLines = File.ReadAllLines(jsonlOut).Select(l => JsonNode.Parse(l)!.AsObject()).ToArray();
        Assert.Equal("header", (string)jsonlLines[0]["type"]!);
        Assert.Equal(3, jsonlLines.Length - 1);
        Assert.Equal("kitambulisho", (string)jsonlLines[1]["form"]!);
        Assert.Equal("identity card", (string)jsonlLines[1]["dictionaryMeaning"]!);
        Assert.Equal(0, builder.Builds);
    }
}
