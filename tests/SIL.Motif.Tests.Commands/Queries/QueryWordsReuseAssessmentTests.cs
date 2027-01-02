using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Tests.Commands.Queries;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Readings;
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

/// <summary>
/// Tests for #2915: <c>query words</c> hydrates matching saved Assessment readings in memory without writing spanless rows
/// into <c>*.v11.gz</c>, fails closed on mismatching invariants, accurately counts <c>maxWords.reused</c>, and honours
/// <c>--no-parse</c> / <c>no_parse</c>.
/// </summary>
[Collection(ParseSettingEnvironmentCollection.Name)]
public sealed class QueryWordsReuseAssessmentTests : IDisposable
{
    private const string FormA = "00000000-0000-0000-0000-0000000000a1";
    private const string MsaA = "00000000-0000-0000-0000-0000000000b1";
    private const string FormB = "00000000-0000-0000-0000-0000000000a2";
    private const string MsaB = "00000000-0000-0000-0000-0000000000b2";
    private const string GrammarDigest = "sha256:1111111111111111111111111111111111111111111111111111111111111111";
    private const string OtherDigest = "sha256:2222222222222222222222222222222222222222222222222222222222222222";
    private const string ParserDigest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string OtherParserDigest = "sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    private readonly string _root = MachineScope.Scratch("SIL.Motif.QueryWordsReuseAssessmentTests", Guid.NewGuid().ToString("N"));
    private string CacheRoot => Path.Combine(_root, "cache");

    public QueryWordsReuseAssessmentTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class FakeBuilder : IRealizesIndexBuilder
    {
        public int Builds { get; private set; }
        public List<IReadOnlyList<string>> Batches { get; } = [];
        public string Digest { get; init; } = GrammarDigest;
        public string EffectiveParserKey { get; init; } = ParserDigest;
        public ParseLimitsUsed? BuilderLimits { get; init; } = new(ParserWorkLimit.Default, 5_000, "test");
        public string Identity => "sha256:" + EffectiveParserKey[(EffectiveParserKey.IndexOf(':') + 1)..];
        public Dictionary<string, (bool Capped, bool TimedOut, string Form, string Msa)> Responses { get; } = new(StringComparer.Ordinal);

        public PreparedGrammar Prepare(string grammarPath, string cacheRoot, CancellationToken cancellationToken) =>
            new(Digest, grammarPath, null);

        public string? ParserKeyFor(string grammarPath) => EffectiveParserKey;

        public ParseLimitsUsed? Limits => BuilderLimits;

        public long? TimeNetMs => BuilderLimits?.TimeoutMs;

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            Builds++;
            Batches.Add([.. words]);
            var path = Path.Combine(Directory.CreateTempSubdirectory("fake-batch").FullName, "analyses.jsonl");
            var lines = words.Select((word, index) =>
            {
                if (Responses.TryGetValue(word, out var custom))
                    return BatchLine(index, word, custom.Capped, custom.TimedOut, custom.Form, custom.Msa, withSpans: true);
                return BatchLine(index, word, capped: false, timedOut: false, FormA, MsaA, withSpans: true);
            });
            File.WriteAllText(path, string.Join('\n', lines) + "\n");
            return path;
        }
    }

    private static string BatchLine(int index, string word, bool capped, bool timedOut, string form, string msa, bool withSpans)
    {
        var analysis = new JsonObject
        {
            ["morphs"] = new JsonArray(new JsonObject
            {
                ["form"] = form,
                ["msa"] = msa,
                ["inflType"] = null,
                ["guessedString"] = null,
            }),
        };
        if (withSpans)
        {
            analysis["morphSpans"] = new JsonObject
            {
                ["surface"] = word,
                ["segmentCount"] = word.Length,
                ["unattributed"] = new JsonArray(),
                ["morphemes"] = new JsonArray(new JsonObject
                {
                    ["item"] = 0,
                    ["reason"] = null,
                    ["rule"] = null,
                    ["spans"] = new JsonArray(new JsonObject
                    {
                        ["offsets"] = new JsonArray(0, word.Length),
                        ["segments"] = new JsonArray(0, word.Length),
                        ["text"] = word,
                    }),
                }),
            };
        }
        return new JsonObject
        {
            ["schema"] = "pangloss.parse-analysis",
            ["schemaVersion"] = 1,
            ["index"] = index,
            ["word"] = word,
            ["elapsedMs"] = 1,
            ["capped"] = capped,
            ["timedOut"] = timedOut,
            ["invalidShape"] = false,
            ["unavailable"] = new JsonArray(),
            ["analyses"] = new JsonArray(analysis),
        }.ToJsonString();
    }

    private OverviewMeasuresFixture CreateProject() =>
        new(_root, new Dictionary<string, int> { ["seed"] = 1 }, setDefaultSelection: false);

    private string WriteCorpus(params string[] words)
    {
        var path = Path.Combine(_root, "words-" + Guid.NewGuid().ToString("N")[..8] + ".tsv");
        File.WriteAllLines(path, words.Select((w, i) => $"{w}\t{i + 1}"));
        return path;
    }

    private string WriteGrammar(string name = "g.txt")
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, "grammar-content");
        return path;
    }

    private static AssessedWord AnalysedWord(string word, string form = FormA, string msa = MsaA, string? lowercaseOf = null) =>
        new(word, WordOutcome.Analysed.ToStoredOutcome(), [], 5)
        {
            ParserWork = 10,
            LowercaseOf = lowercaseOf,
            Morphology = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, word, 0, false, false, false,
                [new ParseAnalysis([new ParseMorph(form, msa, null, null)])], [])
            {
                SchemaVersion = ParseMorphEvidence.SchemaVersion,
            },
        };

    private static AssessedWord NoAnalysisWord(string word, bool screened = false, string? lowercaseOf = null) =>
        new(word, WordOutcome.NoAnalysis.ToStoredOutcome(), [], 1)
        {
            ParserWork = screened ? 0 : 10,
            LowercaseOf = lowercaseOf,
            Morphology = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, word, 0, false, false, false, [], [])
            {
                SchemaVersion = ParseMorphEvidence.SchemaVersion,
                Screened = screened,
            },
        };

    private static AssessedWord CappedWord(string word, bool depthCapped = false)
    {
        var outcome = WordOutcome.Capped.ToStoredOutcome();
        var morphology = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, word, 0, Capped: true, TimedOut: false, InvalidShape: false,
            [new ParseAnalysis([new ParseMorph(FormA, MsaA, null, null)])], [])
        {
            SchemaVersion = ParseMorphEvidence.SchemaVersion,
            DepthCapped = depthCapped,
        };
        return new AssessedWord(word, outcome, [], 5)
        {
            ParserWork = 100,
            Morphology = morphology,
            // Match AssessmentMaterial.From: all stopped rows carry IsIncomplete = true.
            IsIncomplete = ParseEnding.Of(outcome, morphology).Stopped,
        };
    }

    private static AssessedWord TimedOutWord(string word)
    {
        var outcome = WordOutcome.TimedOut.ToStoredOutcome();
        var morphology = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, word, 0, Capped: false, TimedOut: true, InvalidShape: false, [], [])
        {
            SchemaVersion = ParseMorphEvidence.SchemaVersion,
        };
        return new AssessedWord(word, outcome, [], 5000)
        {
            ParserWork = 100,
            Morphology = morphology,
            IsIncomplete = ParseEnding.Of(outcome, morphology).Stopped,
        };
    }

    private static AssessedWord MemoryCappedWord(string word)
    {
        var outcome = WordOutcome.MemoryCapped.ToStoredOutcome();
        var morphology = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, word, 0, Capped: true, TimedOut: false, InvalidShape: false, [], [])
        {
            SchemaVersion = ParseMorphEvidence.SchemaVersion,
            MemoryCapped = true,
        };
        return new AssessedWord(word, outcome, [], 50)
        {
            ParserWork = 100,
            Morphology = morphology,
            IsIncomplete = ParseEnding.Of(outcome, morphology).Stopped,
        };
    }

    private static void RecordAssessment(
        OverviewMeasuresFixture fixture,
        AssessedWord[] words,
        string[]? selectionWords = null,
        string grammarDigest = GrammarDigest,
        string semantics = PanGlossInterfaceVersions.GrammarDigestSemantics,
        string parserKey = ParserDigest,
        ParserWorkLimit? firstPassWork = null,
        ParserWorkLimit? secondPassWork = null,
        bool unboundedStoppedWordRetry = false,
        string? grammarWarnings = null)
    {
        var id = "assess-" + Guid.NewGuid().ToString("N")[..8];
        var work = firstPassWork ?? ParserWorkLimit.Default;
        var selected = selectionWords ?? words.Where(w => w.LowercaseOf is null).Select(w => w.Word).ToArray();
        var scope = ScopeCodec.Write(new StoredScope.Trial("words", selected, [AssessmentKind.Coverage], null, work));
        var retry = secondPassWork is null && !unboundedStoppedWordRetry ? null
            : new StoppedWordRetry(10_000, 1, 1, 0, 1, id + "-retry", "sha256:t1", "sha256:a1", "sha256:t2", "sha256:a2", "")
            {
                SecondPassWorkLimit = unboundedStoppedWordRetry ? null : secondPassWork,
            };
        var evidence = new BatchInvocationEvidence(id, null, "sha256:src", parserKey, null, "sha256:words", null,
            "sha256:tsv", null, "sha256:err", null, work, 1)
        {
            GrammarDigest = grammarDigest,
            GrammarDigestSemantics = semantics,
            StoppedWordRetry = retry,
            GrammarWarnings = grammarWarnings,
        };
        new AssessmentRepository(fixture.Database).Record(new NewAssessmentRecord(id, null, null, "pangloss",
            AssessmentKinds.Coverage, scope, "sha256:scope",
            new AssessmentSubject.Words(Selection.Create("run", selected), "whitespace", "1"),
            JsonSerializer.Serialize(fixture.Token, MotifJson.CreateOptions()), "sha256:out", "sha256:sem",
            "sha256:gram", "fp", "pipe", 0, new AssessmentRecordMaterial.Words(words, evidence), "2026-09-25T10:00:00Z"));
    }

    private CorpusFormsRequest Request(string projectPath, string corpusPath, string grammarPath,
        bool noParse = false, bool readParse = true, bool withParse = false, string? signature = null,
        bool withExport = false, string? where = null) =>
        new(corpusPath, where, grammarPath, ProjectPath: projectPath, Sum: "tokens", NoParse: noParse)
        {
            ReadParse = readParse,
            WithParse = withParse,
            Signature = signature,
            WithExport = withExport,
            MaxWords = "all",
            NamedList = true,
        };

    [Fact]
    public void ReusesMatchingAssessmentReadingsIncludingLowercaseFallbackWithZeroParses()
    {
        using var project = CreateProject();
        var grammar = WriteGrammar();
        var corpus = WriteCorpus("Kala", "bana");
        RecordAssessment(project,
            [
                NoAnalysisWord("Kala"),
                AnalysedWord("kala", FormA, MsaA, lowercaseOf: "Kala"),
                AnalysedWord("bana", FormB, MsaB),
            ],
            selectionWords: ["Kala", "bana"]);

        var builder = new FakeBuilder();
        var catalog = MorphCatalog.From([(MsaA, FormA, "stem", "gloss-a"), (MsaB, FormB, "stem", "gloss-b")]);
        var outcome = CorpusQueryCommand.Forms(
            Request(project.FwDataPath, corpus, grammar, withParse: true),
            TestActors.Person, null, default, builder, CacheRoot, catalog: catalog);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);
        Assert.Equal(0, builder.Builds);
        Assert.True(outcome.Value!.MaxWords!.Reused >= 2);
        Assert.Contains("saved Assessment readings without morph spans or template slots", outcome.Value.ReadingsInfo!.Note);

        // Kala falls back to lowercase twin "kala" with FormA/MsaA, and renders Unplaced("morph_spans_absent") cleanly.
        var kala = outcome.Value.Rows.Single(row => row.Form == "Kala");
        Assert.Equal(1, kala.Readings);
        Assert.NotNull(kala.Parse);
        var json = ParseJson.Of(kala.Parse!, ["en"]);
        var morph = json["readings"]![0]!["morphs"]![0]!;
        Assert.Null(morph["text"]);
        Assert.Null(morph["spans"]);
        Assert.Equal(RealizesReasons.SpansAbsent, morph["spanReason"]!.GetValue<string>());

        // Must NOT write any *.v11.gz cache file from Assessment-only hydration.
        Assert.False(Directory.Exists(CacheRoot) && Directory.EnumerateFiles(CacheRoot, "*.v11.gz").Any());
    }

    [Fact]
    public void ExactCacheHitReportsAccurateReusedCount()
    {
        using var project = CreateProject();
        var grammar = WriteGrammar();
        var corpus = WriteCorpus("alpha", "beta");
        var builder = new FakeBuilder();

        var first = CorpusQueryCommand.Forms(Request(project.FwDataPath, corpus, grammar),
            TestActors.Person, null, default, builder, CacheRoot);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        Assert.Equal(1, builder.Builds);
        Assert.Equal(0, first.Value!.MaxWords!.Reused);

        var second = CorpusQueryCommand.Forms(Request(project.FwDataPath, corpus, grammar),
            TestActors.Person, null, default, builder, CacheRoot);
        Assert.True(second.Succeeded, second.Refusal?.Message);
        Assert.Equal(1, builder.Builds);
        Assert.Equal(2, second.Value!.MaxWords!.Reused);
    }

    [Fact]
    public void PartialHydrationNeverWritesSpanlessAssessmentRowsOrPoisonsFullCacheKey()
    {
        using var project = CreateProject();
        var grammar = WriteGrammar();
        var corpus = WriteCorpus("saved", "fresh");
        RecordAssessment(project, [AnalysedWord("saved", FormA, MsaA)]);

        var builder = new FakeBuilder();
        var first = CorpusQueryCommand.Forms(Request(project.FwDataPath, corpus, grammar),
            TestActors.Person, null, default, builder, CacheRoot);

        Assert.True(first.Succeeded, first.Refusal?.Message);
        Assert.Equal(1, builder.Builds);
        Assert.Equal(["fresh"], builder.Batches.Single());
        Assert.Equal(1, first.Value!.MaxWords!.Reused);

        var cacheFiles = Directory.EnumerateFiles(CacheRoot, "*.v11.gz").ToArray();
        Assert.Single(cacheFiles);
        var fullKey = RealizesParseIndexCache.KeyFor(GrammarDigest, ["saved", "fresh"], builder.Identity);
        Assert.NotEqual(fullKey, Path.GetFileName(cacheFiles[0]));
        using (var stream = File.OpenRead(cacheFiles[0]))
        {
            var cached = RealizesParseIndex.Read(stream)!;
            Assert.NotNull(cached.Get("fresh"));
            Assert.Null(cached.Get("saved"));
        }

        // Second run (normal): reuses fresh from cache + saved from Assessment with zero parses and no failed rows.
        var second = CorpusQueryCommand.Forms(Request(project.FwDataPath, corpus, grammar),
            TestActors.Person, null, default, builder, CacheRoot);
        Assert.True(second.Succeeded, second.Refusal?.Message);
        Assert.Equal(1, builder.Builds);
        Assert.Equal(2, second.Value!.MaxWords!.Reused);
        Assert.All(second.Value.Rows, row => Assert.Equal(ReadingStates.Parsed, row.ParseState));

        // Second run (--no-parse): same success, zero parses, no failed rows.
        var noParse = CorpusQueryCommand.Forms(Request(project.FwDataPath, corpus, grammar, noParse: true),
            TestActors.Person, null, default, builder, CacheRoot);
        Assert.True(noParse.Succeeded, noParse.Refusal?.Message);
        Assert.Equal(1, builder.Builds);
        Assert.Equal(2, noParse.Value!.MaxWords!.Reused);
        Assert.All(noParse.Value.Rows, row => Assert.Equal(ReadingStates.Parsed, row.ParseState));

        var morphs = CorpusQueryCommand.Forms(Request(project.FwDataPath, corpus, grammar, noParse: true, signature: "morphs"),
            TestActors.Person, null, default, builder, CacheRoot);
        Assert.False(morphs.Succeeded);
        Assert.Equal(RefusalCodes.QueryParseIndexCold, morphs.Refusal!.Code);
        Assert.Equal("1", morphs.Refusal.Facts["unparsedWords"]);
        Assert.Equal("1", morphs.Refusal.Facts["savedWords"]);
        Assert.Equal("2", morphs.Refusal.Facts["totalWords"]);
    }

    [Fact]
    public void IncompleteCacheFileAtFullKeyIsIgnoredRatherThanReturningFailedRows()
    {
        using var project = CreateProject();
        var grammar = WriteGrammar();
        var corpus = WriteCorpus("saved", "fresh");
        RecordAssessment(project, [AnalysedWord("saved", FormA, MsaA)]);

        var builder = new FakeBuilder();
        Directory.CreateDirectory(CacheRoot);
        var fullPath = Path.Combine(CacheRoot, RealizesParseIndexCache.KeyFor(GrammarDigest, ["saved", "fresh"], builder.Identity));
        using (var stream = File.Create(fullPath))
            new RealizesParseIndex(new Dictionary<string, IndexedWord>(StringComparer.Ordinal)
            {
                ["fresh"] = new(IndexedStatus.Ok, [new([new(FormA, MsaA)])]),
            }).Write(stream);

        var outcome = CorpusQueryCommand.Forms(Request(project.FwDataPath, corpus, grammar, noParse: true),
            TestActors.Person, null, default, builder, CacheRoot);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(0, builder.Builds);
        Assert.All(outcome.Value!.Rows, row => Assert.Equal(ReadingStates.Parsed, row.ParseState));
    }

    [Theory]
    [InlineData("digest")]
    [InlineData("semantics")]
    [InlineData("parser")]
    [InlineData("work")]
    [InlineData("second-pass")]
    [InlineData("warning")]
    public void MismatchedAssessmentInvariantsFailClosedAndDoNotReuse(string mismatch)
    {
        using var project = CreateProject();
        var grammar = WriteGrammar();
        var corpus = WriteCorpus("alpha");
        var firstWork = ParserWorkLimit.Default;
        var secondWork = new ParserWorkLimit(50_000L);
        RecordAssessment(project, [AnalysedWord("alpha")],
            grammarDigest: mismatch == "digest" ? OtherDigest : GrammarDigest,
            semantics: mismatch == "semantics" ? "other-semantics" : PanGlossInterfaceVersions.GrammarDigestSemantics,
            parserKey: mismatch == "parser" ? OtherParserDigest : ParserDigest,
            firstPassWork: mismatch == "work" ? new ParserWorkLimit(10L) : firstWork,
            secondPassWork: mismatch == "second-pass" ? new ParserWorkLimit(99_999L) : null,
            grammarWarnings: mismatch == "warning" ? "warning: rule X cannot be loaded as an affix rule" : null);

        var builder = new FakeBuilder
        {
            BuilderLimits = new(firstWork, 5_000, "test")
            {
                SecondPass = mismatch == "second-pass" ? new ParsePassLimits(secondWork, 10_000) : null,
            },
        };
        var outcome = CorpusQueryCommand.Forms(Request(project.FwDataPath, corpus, grammar, noParse: true),
            TestActors.Person, null, default, builder, CacheRoot);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.QueryParseIndexCold, outcome.Refusal!.Code);
        Assert.Equal("1", outcome.Refusal.Facts["unparsedWords"]);
        Assert.Equal(0, builder.Builds);
    }

    [Fact]
    public void UnboundedStoppedWordRetryFailsClosedAndDoesNotReuse()
    {
        using var project = CreateProject();
        var grammar = WriteGrammar();
        var corpus = WriteCorpus("alpha");
        RecordAssessment(project, [AnalysedWord("alpha")], unboundedStoppedWordRetry: true);

        var builder = new FakeBuilder();
        var outcome = CorpusQueryCommand.Forms(Request(project.FwDataPath, corpus, grammar, noParse: true),
            TestActors.Person, null, default, builder, CacheRoot);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.QueryParseIndexCold, outcome.Refusal!.Code);
        Assert.Equal(0, builder.Builds);
    }

    [Fact]
    public void AnalysedRowMarkedIncompleteIsRejected()
    {
        using var project = CreateProject();
        var grammar = WriteGrammar();
        var corpus = WriteCorpus("alpha");
        var incomplete = AnalysedWord("alpha") with { IsIncomplete = true };
        RecordAssessment(project, [incomplete]);

        var builder = new FakeBuilder();
        var outcome = CorpusQueryCommand.Forms(Request(project.FwDataPath, corpus, grammar, noParse: true),
            TestActors.Person, null, default, builder, CacheRoot);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.QueryParseIndexCold, outcome.Refusal!.Code);
        Assert.Equal(0, builder.Builds);
    }

    [Fact]
    public void RealStoppedAssessmentRowsAreReturnedUnderNoParseAndDepthCappedStaysSettled()
    {
        var timedOut = TimedOutWord("slow");
        var memoryCapped = MemoryCappedWord("oom");
        var depthCapped = CappedWord("depth", depthCapped: true);
        Assert.True(timedOut.IsIncomplete);
        Assert.True(memoryCapped.IsIncomplete);
        Assert.True(depthCapped.IsIncomplete);

        using var project = CreateProject();
        var grammar = WriteGrammar();
        var corpus = WriteCorpus("slow", "oom", "depth");
        RecordAssessment(project, [timedOut, memoryCapped, depthCapped]);

        var builder = new FakeBuilder
        {
            BuilderLimits = new(ParserWorkLimit.Default, 5_000, "test")
            {
                SecondPass = new ParsePassLimits(new ParserWorkLimit(50_000L), 10_000),
            },
        };
        var noParse = CorpusQueryCommand.Forms(Request(project.FwDataPath, corpus, grammar, noParse: true),
            TestActors.Person, null, default, builder, CacheRoot);
        Assert.True(noParse.Succeeded, noParse.Refusal?.Message);
        Assert.Equal(0, builder.Builds);
        Assert.Equal(ReadingStates.TimedOut, noParse.Value!.Rows.Single(r => r.Form == "slow").ParseState);
        Assert.Equal(ReadingStates.MemoryCapped, noParse.Value.Rows.Single(r => r.Form == "oom").ParseState);
        Assert.Equal(ReadingStates.Capped, noParse.Value.Rows.Single(r => r.Form == "depth").ParseState);
    }

    [Fact]
    public void PartialTimeoutWideningCountsUnchangedWordsAsReused()
    {
        var grammar = WriteGrammar();
        var shortBuilder = new FakeBuilder
        {
            BuilderLimits = new(ParserWorkLimit.Default, 1_000, "short"),
            Responses = { ["slow"] = (false, true, FormA, MsaA) },
        };
        var first = RealizesParseIndexCache.GetOrBuild(CacheRoot, grammar, ["fast", "slow"], shortBuilder, _ => { }, default);
        Assert.True(first.Built);
        Assert.Equal(1, shortBuilder.Builds);

        var longBuilder = new FakeBuilder
        {
            BuilderLimits = new(ParserWorkLimit.Default, 10_000, "long"),
        };
        var widened = RealizesParseIndexCache.GetOrBuild(CacheRoot, grammar, ["fast", "slow"], longBuilder, _ => { }, default);
        Assert.False(widened.Built);
        Assert.Equal(1, longBuilder.Builds);
        Assert.Equal(["slow"], longBuilder.Batches.Single());
        Assert.Equal(1, widened.Borrowed);
    }

    [Theory]
    [InlineData("cause")]
    [InlineData("cause.detail")]
    [InlineData("ambiguity")]
    [InlineData("ambiguity.ids")]
    [InlineData("morph-seq")]
    [InlineData("stem-allomorph")]
    [InlineData("stem-prev")]
    [InlineData("stem-next")]
    public void SpanDependentColumnsSkipAssessmentHydration(string column)
    {
        using var project = CreateProject();
        var grammar = WriteGrammar();
        var corpus = WriteCorpus("alpha");
        RecordAssessment(project, [AnalysedWord("alpha")]);

        var builder = new FakeBuilder();
        var catalog = MorphCatalog.From([(MsaA, FormA, "stem", "gloss-a")]);
        var req = Request(project.FwDataPath, corpus, grammar, noParse: true, where: $"{column} exists");
        var outcome = CorpusQueryCommand.Forms(req, TestActors.Person, null, default, builder, CacheRoot, catalog: catalog);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.QueryParseIndexCold, outcome.Refusal!.Code);
        Assert.Equal(0, builder.Builds);
    }

    [Fact]
    public void NoParseVsAndTwinReportExactSideAndCounts()
    {
        using var project = CreateProject();
        var atGrammar = WriteGrammar("at.txt");
        var vsGrammar = WriteGrammar("vs.txt");
        var corpus = WriteCorpus("alpha");
        RecordAssessment(project, [AnalysedWord("alpha")]);

        using var hook = ReadingIdentities.OpenHook.Set(_ => new StubIdentity());
        var atBuilder = new FakeBuilder { Digest = GrammarDigest };
        var vsOutcome = CorpusQueryCommand.Forms(
            new CorpusFormsRequest(corpus, null, atGrammar, ProjectPath: project.FwDataPath, Sum: "tokens", NoParse: true, BaselineGrammarPath: vsGrammar)
            {
                ReadParse = true,
                MaxWords = "all",
                NamedList = true,
            },
            TestActors.Person, null, default, new SplitDigestBuilder(atGrammar, GrammarDigest, vsGrammar, OtherDigest), CacheRoot);
        Assert.False(vsOutcome.Succeeded);
        Assert.Equal(RefusalCodes.QueryParseIndexCold, vsOutcome.Refusal!.Code);
        Assert.Equal("vs", vsOutcome.Refusal.Facts["side"]);
        Assert.Equal("1", vsOutcome.Refusal.Facts["unparsedWords"]);

        var twinOutcome = CorpusQueryCommand.Forms(
            new CorpusFormsRequest(corpus, "form ~ \"^a(.*)$\"", atGrammar, ProjectPath: project.FwDataPath, Sum: "tokens", NoParse: true, Twin: ["b$1"])
            {
                ReadParse = true,
                MaxWords = "all",
                NamedList = true,
            },
            TestActors.Person, null, default, atBuilder, CacheRoot);
        Assert.False(twinOutcome.Succeeded);
        Assert.Equal(RefusalCodes.QueryParseIndexCold, twinOutcome.Refusal!.Code);
        Assert.Equal("twin", twinOutcome.Refusal.Facts["side"]);
        Assert.Equal("1", twinOutcome.Refusal.Facts["unparsedWords"]);
    }

    private sealed class SplitDigestBuilder(string atPath, string atDigest, string vsPath, string vsDigest) : IRealizesIndexBuilder
    {
        public string Identity => "sha256:" + ParserDigest[(ParserDigest.IndexOf(':') + 1)..];
        public string? ParserKeyFor(string grammarPath) => ParserDigest;
        public ParseLimitsUsed? Limits => new(ParserWorkLimit.Default, 5_000, "test");
        public PreparedGrammar Prepare(string grammarPath, string cacheRoot, CancellationToken cancellationToken) =>
            new(grammarPath == atPath ? atDigest : grammarPath == vsPath ? vsDigest : OtherDigest, grammarPath, null);
        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Must not build under --no-parse.");
    }

    [Fact]
    public void RefuseListedStemGuessesKeyMismatchDoesNotReuse()
    {
        using var project = CreateProject();
        var grammar = WriteGrammar();
        var corpus = WriteCorpus("alpha");
        // Stored without refuse-listed-stem-guesses.
        RecordAssessment(project, [AnalysedWord("alpha")], parserKey: ParserDigest);

        // Queried with refuse-listed-stem-guesses enabled.
        var refusedKey = ListedStemGuesses.ParserKey(ParserDigest, true);
        var builder = new FakeBuilder { EffectiveParserKey = refusedKey };
        var outcome = CorpusQueryCommand.Forms(Request(project.FwDataPath, corpus, grammar, noParse: true),
            TestActors.Person, null, default, builder, CacheRoot);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.QueryParseIndexCold, outcome.Refusal!.Code);
        Assert.Equal(0, builder.Builds);
    }

    [Fact]
    public void HcRslEnvironmentVariableFailsClosed()
    {
        using var project = CreateProject();
        var grammar = WriteGrammar();
        var corpus = WriteCorpus("alpha");
        RecordAssessment(project, [AnalysedWord("alpha")]);

        using (TestProcessEnvironment.Set("HC_RSL", "1"))
        {
            var builder = new FakeBuilder();
            var outcome = CorpusQueryCommand.Forms(Request(project.FwDataPath, corpus, grammar, noParse: true),
                TestActors.Person, null, default, builder, CacheRoot);

            Assert.False(outcome.Succeeded);
            Assert.Equal(RefusalCodes.QueryParseIndexCold, outcome.Refusal!.Code);
            Assert.Equal(0, builder.Builds);
        }
    }

    [Fact]
    public void NoParseSucceedsOnSavedReadingsAndRefusesPartialCoverageWithCounts()
    {
        using var project = CreateProject();
        var grammar = WriteGrammar();
        RecordAssessment(project, [AnalysedWord("saved1"), AnalysedWord("saved2")]);

        var allSaved = WriteCorpus("saved1", "saved2");
        var builder = new FakeBuilder();
        var ok = CorpusQueryCommand.Forms(Request(project.FwDataPath, allSaved, grammar, noParse: true),
            TestActors.Person, null, default, builder, CacheRoot);
        Assert.True(ok.Succeeded, ok.Refusal?.Message);
        Assert.Equal(0, builder.Builds);
        Assert.Equal(2, ok.Value!.MaxWords!.Reused);

        var partial = WriteCorpus("saved1", "saved2", "missing1");
        var refused = CorpusQueryCommand.Forms(Request(project.FwDataPath, partial, grammar, noParse: true),
            TestActors.Person, null, default, builder, CacheRoot);
        Assert.False(refused.Succeeded);
        Assert.Equal(RefusalCodes.QueryParseIndexCold, refused.Refusal!.Code);
        Assert.Equal("1", refused.Refusal.Facts["unparsedWords"]);
        Assert.Equal("3", refused.Refusal.Facts["totalWords"]);
        Assert.Equal("2", refused.Refusal.Facts["savedWords"]);
        Assert.Equal("at", refused.Refusal.Facts["side"]);
        Assert.Contains("--no-parse", refused.Refusal.Facts["next"]);
        Assert.Equal(0, builder.Builds);
    }

    [Fact]
    public void NoParseReturnsCachedTimedOutAndMemoryCappedOutcomesWithoutReparsing()
    {
        using var project = CreateProject();
        var grammar = WriteGrammar();
        var corpus = WriteCorpus("slow", "oom", "screened");
        RecordAssessment(project, [TimedOutWord("slow"), MemoryCappedWord("oom"), NoAnalysisWord("screened", screened: true)]);

        var builder = new FakeBuilder();
        var noParse = CorpusQueryCommand.Forms(Request(project.FwDataPath, corpus, grammar, noParse: true),
            TestActors.Person, null, default, builder, CacheRoot);
        Assert.True(noParse.Succeeded, noParse.Refusal?.Message);
        Assert.Equal(0, builder.Builds);
        Assert.Equal("timed-out", noParse.Value!.Rows.Single(r => r.Form == "slow").ParseState);
        Assert.Equal("memory-capped", noParse.Value.Rows.Single(r => r.Form == "oom").ParseState);
        Assert.Equal(ReadingStates.None, noParse.Value.Rows.Single(r => r.Form == "screened").ParseState);

        // Normal mode still re-parses transient rows (slow, oom), reusing only settled screened row.
        var normal = CorpusQueryCommand.Forms(Request(project.FwDataPath, corpus, grammar, noParse: false),
            TestActors.Person, null, default, builder, CacheRoot);
        Assert.True(normal.Succeeded, normal.Refusal?.Message);
        Assert.Equal(1, builder.Builds);
        Assert.Equal(["oom", "slow"], builder.Batches.Single().Order(StringComparer.Ordinal));
    }

    [Fact]
    public void DepthCappedIsSettledWhileWorkCappedWithoutMatchingSecondPassIsNot()
    {
        using var project = CreateProject();
        var grammar = WriteGrammar();
        var corpus = WriteCorpus("depth", "workcap");
        RecordAssessment(project, [CappedWord("depth", depthCapped: true), CappedWord("workcap", depthCapped: false)]);

        var builder = new FakeBuilder
        {
            BuilderLimits = new(ParserWorkLimit.Default, 5_000, "test")
            {
                SecondPass = new ParsePassLimits(new ParserWorkLimit(50_000L), 10_000),
            },
        };
        var normal = CorpusQueryCommand.Forms(Request(project.FwDataPath, corpus, grammar, noParse: false),
            TestActors.Person, null, default, builder, CacheRoot);
        Assert.True(normal.Succeeded, normal.Refusal?.Message);
        Assert.Equal(1, builder.Builds);
        Assert.Equal(["workcap"], builder.Batches.Single());
    }

    [Fact]
    public void SpanRequiringQueriesSkipAssessmentHydration()
    {
        using var project = CreateProject();
        var grammar = WriteGrammar();
        var corpus = WriteCorpus("alpha");
        RecordAssessment(project, [AnalysedWord("alpha")]);

        var builder = new FakeBuilder();
        var byMorphs = CorpusQueryCommand.Forms(Request(project.FwDataPath, corpus, grammar, noParse: true, signature: "morphs"),
            TestActors.Person, null, default, builder, CacheRoot);
        Assert.False(byMorphs.Succeeded);
        Assert.Equal(RefusalCodes.QueryParseIndexCold, byMorphs.Refusal!.Code);

        var forExport = CorpusQueryCommand.Forms(Request(project.FwDataPath, corpus, grammar, noParse: true, withExport: true),
            TestActors.Person, null, default, builder, CacheRoot);
        Assert.False(forExport.Succeeded);
        Assert.Equal(RefusalCodes.QueryParseIndexCold, forExport.Refusal!.Code);
        Assert.Equal(0, builder.Builds);
    }

    [Fact]
    public void NoParseRefusesNonWordsSubjectsAndPair()
    {
        var entries = SubjectQueryCommand.Run(new SubjectQueryRequest(null, "entries", NoParse: true), TestActors.Person);
        Assert.False(entries.Succeeded);
        Assert.Equal("no-parse", entries.Refusal!.Facts["argument"]);

        var corpus = WriteCorpus("a", "ab");
        var pair = SubjectQueryCommand.Run(new SubjectQueryRequest(null, "words", In: "corpus:" + corpus, Pair: "suffix", NoParse: true), TestActors.Person);
        Assert.False(pair.Succeeded);
        Assert.Equal("no-parse", pair.Refusal!.Facts["argument"]);
    }

    private sealed class StubIdentity : IReadingIdentity
    {
        public string Identity(IReadOnlyList<(string Form, string Msa, string? InflType)> morphs, SignatureForm form) =>
            string.Join("+", morphs.Select(m => (form == SignatureForm.Morphs ? "" : m.Form + ":") + m.Msa + ":" + m.InflType));
        public string? EntryOf(string form) => null;
        public void Dispose() { }
    }

    [Fact]
    public void ReusesAssessmentReadingsWithVsExportAndZeroParses()
    {
        using var project = CreateProject();
        var grammar = project.FwDataPath;
        var corpus = WriteCorpus("alpha");
        RecordAssessment(project, [AnalysedWord("alpha", FormA, MsaA)]);

        var exportPath = Path.Combine(_root, "old.export");
        var exportWord = new WordsExportWord("alpha", 1, ReadingStates.Parsed,
            [new WordsExportReading(
                new WordReading([new ReadingMorph(FormA, MsaA, "alpha", new MorphPlace.Placed([new MorphSpan(0, 5)]))],
                    Identity: $"{FormA}:{MsaA}:"),
                $"{MsaA}:",
                [null])]);
        using (var writer = new StreamWriter(exportPath, false, new System.Text.UTF8Encoding(false)) { NewLine = "\n" })
            WordsExportFile.Write(writer,
                new ExportHeader(WordsExportFormat.Marker, WordsExportFormat.Version, "old", GrammarDigest, "baseline", "file:" + corpus, null, null, 1, null),
                [exportWord]);

        using var hook = ReadingIdentities.OpenHook.Set(_ => new StubIdentity());
        var builder = new FakeBuilder();
        var outcome = CorpusQueryCommand.Forms(
            new CorpusFormsRequest(corpus, null, grammar, ProjectPath: project.FwDataPath, Sum: "tokens", NoParse: true)
            {
                ReadParse = true,
                ExportVs = true,
                BaselineExportPath = exportPath,
                MaxWords = "all",
                NamedList = true,
            },
            TestActors.Person, null, default, builder, CacheRoot);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);
        Assert.Equal(0, builder.Builds);
        Assert.Equal(1, outcome.Value!.MaxWords!.Reused);
        Assert.Equal("alpha", outcome.Value.Rows.Single().Form);
        Assert.False(Directory.Exists(CacheRoot) && Directory.EnumerateFiles(CacheRoot, "*.v11.gz").Any());
    }

    [Fact]
    public void NoParseRefusesPhonPredicateWithoutLaunchingPanGloss()
    {
        using var project = CreateProject();
        var grammar = WriteGrammar();
        var corpus = WriteCorpus("alpha");
        var builder = new FakeBuilder();
        var outcome = CorpusQueryCommand.Forms(Request(project.FwDataPath, corpus, grammar, noParse: true, readParse: true, where: "phon(C V)"),
            TestActors.Person, null, default, builder, CacheRoot);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.QueryParseIndexCold, outcome.Refusal!.Code);
        Assert.Equal("phon", outcome.Refusal.Facts["side"]);
        Assert.Equal(0, builder.Builds);
    }

    [Fact]
    public void NoParseRefusesRealizesPossibleWithoutLaunchingPanGloss()
    {
        using var project = CreateProject();
        var grammar = WriteGrammar();
        var corpus = WriteCorpus("alpha");
        var builder = new FakeBuilder();
        var outcome = CorpusQueryCommand.Forms(
            Request(project.FwDataPath, corpus, grammar, noParse: true, readParse: false,
                where: $"realizes(msa:{MsaA}, possible)"),
            TestActors.Person, null, default, builder, CacheRoot);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.QueryParseIndexCold, outcome.Refusal!.Code);
        Assert.Equal("realizes", outcome.Refusal.Facts["side"]);
        Assert.Equal(0, builder.Builds);
    }

    [Fact]
    public void NoParseAllowsRealizesAttestedFromSavedAssessmentWithWholeWordFallback()
    {
        using var project = CreateProject();
        var grammar = WriteGrammar();
        RecordAssessment(project, [AnalysedWord("alpha", FormA, MsaA)]);
        var builder = new FakeBuilder();
        var hydrated = SavedAssessmentReadings.Read(project.FwDataPath, grammar, GrammarDigest, ["alpha"], builder, includeTransient: true);
        Assert.True(hydrated.ContainsKey("alpha"));

        var (variants, report) = RealizesCorpusSource.Collect(
            new RealizesParseIndex(hydrated), (Built: false, Seconds: 0),
            new RealizesTarget(null, MsaA, null), [("alpha", 3L)], default);

        Assert.Equal(0, builder.Builds);
        Assert.Equal(1, report.WithMorpheme);
        Assert.Equal(1, report.WholeWord);
        Assert.Equal(0, report.Placed);
        var form = Assert.Single(variants.Forms);
        Assert.Equal("alpha", form.Form);
        Assert.Equal(RealizesCorpusSource.WholeWordSource, form.Source);
    }

    [Fact]
    public void SavedAssessmentReadingsSeesBothStandalonePastedWordsRunsAfterSweep()
    {
        using var project = CreateProject();
        var grammar = WriteGrammar();
        var tokenJson = JsonSerializer.Serialize(project.Token, MotifJson.CreateOptions());
        var invocations = new SIL.Motif.Worker.Store.RetainedInvocationRepository(project.Database);

        void RecordPasted(string id, AssessedWord word, DateTimeOffset savedUtc)
        {
            var selection = Selection.Create("run", [word.Word]);
            var scope = ScopeCodec.Write(new StoredScope.Trial("words", [word.Word], [AssessmentKind.Coverage], null, ParserWorkLimit.Default));
            var evidence = new BatchInvocationEvidence(id, null, "sha256:src", ParserDigest, null, "sha256:words", null,
                "sha256:tsv", null, "sha256:err", null, ParserWorkLimit.Default, 1)
            {
                GrammarDigest = GrammarDigest,
                GrammarDigestSemantics = PanGlossInterfaceVersions.GrammarDigestSemantics,
            };
            var descriptor = new SelectionDescriptor([], [word.Word], false, false, null, null,
                [word.Word], selection.Sha256, [new("pasted-words", 1)]);
            descriptor = descriptor with { DescriptorSha256 = SIL.Motif.Contract.Canonicalization.SelectionDescriptorDigest.Compute(descriptor) };
            var retained = new SIL.Motif.Worker.Store.RetainedInvocationRecord(
                id, "k", project.Token, "C:/b", "C:/b/p.fwdata", savedUtc, savedUtc, savedUtc,
                descriptor, "pangloss", scope, "sha256:scope", id,
                [new SIL.Motif.Worker.Store.RetainedInvocationMember(AssessmentKinds.Coverage, id)]);
            var record = new NewAssessmentRecord(id, null, null, "pangloss",
                AssessmentKinds.Coverage, scope, "sha256:scope",
                new AssessmentSubject.Words(selection, "whitespace", "1"),
                tokenJson, "sha256:out", "sha256:sem", "sha256:src", "fp", "pipe", 0,
                new AssessmentRecordMaterial.Words([word], evidence), savedUtc.ToString("O"));
            invocations.Record(retained, [record]);
        }

        RecordPasted("paste-a", AnalysedWord("alpha", FormA, MsaA), DateTimeOffset.UtcNow.AddMinutes(-5));
        RecordPasted("paste-b", AnalysedWord("beta", FormA, MsaA), DateTimeOffset.UtcNow.AddMinutes(-1));

        using (var lease = SIL.Motif.Host.Store.ProjectParseLease.TryAcquire(project.Database)!)
        using (var connection = project.Database.OpenConnection())
        using (var transaction = connection.BeginTransaction())
        {
            Assert.Equal(0, SIL.Motif.Worker.Store.AssessmentRetention.SweepStandalone(
                connection, transaction, lease, SIL.Motif.Worker.Store.AssessmentRetention.StandaloneRetainedPerKind, []));
            transaction.Commit();
        }

        var builder = new FakeBuilder();
        var hydrated = SavedAssessmentReadings.Read(project.FwDataPath, grammar, GrammarDigest, ["alpha", "beta"], builder, includeTransient: true);
        Assert.Equal(0, builder.Builds);
        Assert.True(hydrated.ContainsKey("alpha"));
        Assert.True(hydrated.ContainsKey("beta"));
    }
}
