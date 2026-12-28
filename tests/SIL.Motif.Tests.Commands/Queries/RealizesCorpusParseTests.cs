using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using System.Diagnostics;
using SIL.Motif.Host.Platform;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Host.Timing;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// <c>realizes(M, attested)</c> from the corpus parse: the index is one <c>batch --analyses --morph-spans</c> recorded from the pinned
/// PanGloss (<see cref="RecordedParse"/>) and replayed, and each matching word gives its piece from the spans with nothing traced.
/// </summary>
public sealed class RealizesCorpusParseTests : IDisposable
{
    private const string Suffix = "aefb1a12-318b-4a3d-9199-97bd2c6d0867:26438485-59b3-4166-9401-f767251e5508";
    private const string RootMsa = "568c4482-a8ab-46c5-8434-beadf5fcd625";

    private readonly string _folder = Directory.CreateTempSubdirectory("realizes-parse").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    /// <summary>The recording with one line edited; only the fields a test names change.</summary>
    private static string Derived(int line, Action<JsonObject> edit, string? word = null)
    {
        var lines = RecordedParse.BatchAnalyses.Split('\n');
        var row = JsonNode.Parse(lines[line])!.AsObject();
        if (word is not null) row["word"] = word;
        edit(row);
        lines[line] = row.ToJsonString();
        return string.Join("\n", lines);
    }

    private static JsonObject Spans(JsonObject row) => row["analyses"]![0]!["morphSpans"]!.AsObject();

    private static JsonObject Morpheme(JsonObject row, int item) => Spans(row)["morphemes"]![item]!.AsObject();

    private sealed class RecordedIndex(string recording = RecordedParse.BatchAnalyses, string identity = "recorded-build-0001") : IRealizesIndexBuilder
    {
        public int Builds { get; private set; }

        public string Identity { get; } = identity.PadRight(16, (char)48);

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            Builds++;
            var path = Path.Combine(Directory.CreateTempSubdirectory("recorded-index").FullName, "analyses.jsonl");
            File.WriteAllText(path, recording);
            return path;
        }
    }

    private string Grammar => Path.Combine(_folder, "grammar.fwdata");

    private CommandOutcome<CorpusFormsResponse> Run(string where, string[] words,
        RecordedIndex? index = null, List<string>? notices = null, IRealizesIndexBuilder? builder = null)
    {
        var path = Path.Combine(_folder, "words.tsv");
        File.WriteAllText(path, string.Concat(words.Select((word, position) => word + "\t" + Math.Max(1, 10 - position) + "\n")));
        if (!File.Exists(Grammar)) File.WriteAllText(Grammar, "grammar one");
        return CorpusQueryCommand.Forms(new CorpusFormsRequest(path, Where: where, GrammarPath: Grammar), TestActors.Person, null, default,
            builder ?? index ?? new RecordedIndex(), Path.Combine(_folder, "cache"), (notices ?? []).Add);
    }

    private sealed class ByGrammar(string baseRecording, string nowRecording) : IRealizesIndexBuilder
    {
        public string Identity { get; } = "realizes-by-grammar".PadRight(19, '0')[..16];

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            var path = Path.Combine(Directory.CreateTempSubdirectory("recorded-index").FullName, "analyses.jsonl");
            File.WriteAllText(path, File.ReadAllText(grammarPath) == "base" ? baseRecording : nowRecording);
            return path;
        }
    }

    [Fact]
    public void AVsRealizesAsksTheVsGrammarsOwnIndexAndNotTheAtGrammars()
    {
        var before = Path.Combine(_folder, "before.fwdata");
        var now = Path.Combine(_folder, "now.fwdata");
        File.WriteAllText(before, "base");
        File.WriteAllText(now, "now");
        // The --at grammar's batch gives no word any analysis, so no piece is read from it.
        var emptied = string.Join("\n", RecordedParse.BatchAnalyses.Split('\n').Where(line => line.Length > 0)
            .Select(line => { var row = JsonNode.Parse(line)!.AsObject(); row["analyses"] = new JsonArray(); return row.ToJsonString(); }));
        var builder = new ByGrammar(RecordedParse.BatchAnalyses, emptied);
        var path = Path.Combine(_folder, "words-vs.tsv");
        File.WriteAllText(path, "tikas\t10\ntika\t9\nitkas\t8\n");
        CommandOutcome<CorpusFormsResponse> Forms(string where, string? vs) => CorpusQueryCommand.Forms(
            new CorpusFormsRequest(path, Where: where, GrammarPath: now, BaselineGrammarPath: vs), TestActors.Person, null, default, builder, Path.Combine(_folder, "cache-vs"));
        var term = $"realizes({Suffix}, attested)";
        var atOnly = Forms(term, null);
        Assert.Equal("query.realizes-no-parses", atOnly.Refusal!.Code);
        var asked = Forms("vs." + term, before);
        Assert.True(asked.Succeeded, asked.Refusal?.Message);
        Assert.Equal(["tikas", "itkas"], asked.Value!.Rows.Select(row => row.Form));
        Assert.Equal("query.realizes-no-parses", Forms(term, before).Refusal!.Code);
    }

    [Fact]
    public void TheMorphemesPieceIsReadFromTheIndexSpansAndTheSearchRunsOverTheWholeCorpus()
    {
        var outcome = Run($"realizes({Suffix}, attested)", ["tikas", "tika", "itkas", "zzz"]);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var set = Assert.Single(outcome.Value!.Realizes!);
        var form = Assert.Single(set.Forms);
        Assert.Equal(("s", "corpus-parse", 2), (form.Form, form.Source, form.Words));
        Assert.Equal(("readings", "", "exact"), (set.Pattern.Kind, set.Pattern.Text, set.Pattern.Segmentation));
        Assert.Equal(["tikas", "itkas"], outcome.Value.Rows.Select(row => row.Form));
        var parse = set.Parse!;
        Assert.Equal((4, 4, 2, 0, 1, 2, 0), (parse.Types, parse.Parsed, parse.WithMorpheme, parse.NoAnalysis, parse.Unsegmentable, parse.Placed, parse.WholeWord));
        Assert.True(parse.IndexBuilt);
    }

    // Lookalike words end in the suffix's text but read as the bare root.
    private static string WithLookalikes(params string[] lookalikes)
    {
        var lines = RecordedParse.BatchAnalyses.Split('\n').Take(3).ToList();
        foreach (var word in lookalikes)
        {
            var row = JsonNode.Parse(lines[1])!.AsObject();
            row["word"] = word;
            lines.Add(row.ToJsonString());
        }
        return string.Join("\n", lines);
    }

    [Fact]
    public void TheListedWordsAreExactlyThoseWhoseReadingsUseTheMorphemeAndTheirCountIsTheHeadersCount()
    {
        string[] words = ["tikas", "itkas", "pas", "xs", "zas", "tika"];
        var outcome = Run($"realizes({Suffix}, attested)", words, index: new RecordedIndex(WithLookalikes("pas", "xs", "zas")));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var set = Assert.Single(outcome.Value!.Realizes!);
        // The old text search found pas, xs and zas as well, for they end in s.
        Assert.Equal(["tikas", "itkas"], outcome.Value.Rows.Select(row => row.Form));
        Assert.Equal(outcome.Value.Matched, set.Parse!.WithMorpheme);
        Assert.True(set.Complete);
        Assert.Equal("readings", set.Pattern.Kind);
        var negated = Run($"not realizes({Suffix}, attested)", words, index: new RecordedIndex(WithLookalikes("pas", "xs", "zas")));
        Assert.Equal(["pas", "tika", "xs", "zas"], negated.Value!.Rows.Select(row => row.Form).Order(StringComparer.Ordinal));
    }

    private static readonly string[] Lookalikes = ["pas", "xs", "zas"];

    private static readonly string[] LookalikeWords = ["tikas", "itkas", "pas", "xs", "zas", "tika"];

    private IEnumerable<string> Listed(string where, string? recording = null) =>
        Run(where, LookalikeWords, index: new RecordedIndex(recording ?? WithLookalikes(Lookalikes))).Value!.Rows.Select(row => row.Form);

    [Fact]
    public void AnIdTargetListsTheWordsWhoseReadingsCarryThatIdAndAnEntryTargetMatchesAnyOfItsAnalyses()
    {
        Assert.Equal(new[] { "tikas", "tika", "pas", "xs", "zas" }.Order(StringComparer.Ordinal), Listed($"realizes({RootMsa}, attested)").Order(StringComparer.Ordinal));
        var entry = new RealizesTarget("e", null, null, MsaIds: new HashSet<string>(["m1", "m2"], StringComparer.OrdinalIgnoreCase));
        Assert.True(entry.Matches(new IndexedMorph("f", "m2")));
        Assert.False(entry.Matches(new IndexedMorph("f", "m3")));
    }

    [Fact]
    public void TwoRealizesTermsJoinedByOrListTheUnionOfTheirReadings()
    {
        Assert.Equal(new[] { "tikas", "itkas", "tika", "pas", "xs", "zas" }.Order(StringComparer.Ordinal),
            Listed($"realizes({Suffix}, attested) or realizes({RootMsa}, attested)").Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ARealizesTermCombinesWithAnotherWhereTerm()
    {
        // tokens run 10, 9, 8 ... down the word list; itkas has 9 and tikas 10.
        Assert.Equal(["tikas"], Listed($"realizes({Suffix}, attested) and tokens > 9"));
    }

    [Fact]
    public void AnAtGrammarThatParsesFewerWordsWithTheMorphListsOnlyThose()
    {
        // The proposal's own parse carries the suffix on tikas alone; itkas reads without it.
        var proposal = WithLookalikes(Lookalikes).Split('\n').ToList();
        var row = JsonNode.Parse(proposal[2])!.AsObject();
        row["analyses"] = new JsonArray();
        proposal[2] = row.ToJsonString();
        Assert.Equal(["tikas"], Listed($"realizes({Suffix}, attested)", string.Join("\n", proposal)));
    }

    [Fact]
    public void ASearchTermIsNotFlaggedBroadWhenItMatchesFewTypes()
    {
        string[] words = ["tikas", "itkas", .. Enumerable.Range(0, 18).Select(i => "w" + i)];
        var outcome = Run($"realizes({Suffix}, attested)", words);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var set = outcome.Value!.Realizes!.Single();
        Assert.False(set.Pattern.OverBroad);
        Assert.Null(set.Pattern.Broadest);
    }

    [Fact]
    public void EachPieceIsSearchedWithTheContextOfItsOpenSide()
    {
        var target = new RealizesTarget(null, "m", null);
        var root = new RealizesTarget(null, "m", null, IsRoot: true);
        Assert.Equal("ang$", RealizesPatternCompiler.Show(RealizesCorpusSource.Term("tinuang", "a", 4, target)));
        Assert.Equal("an$", RealizesPatternCompiler.Show(RealizesCorpusSource.Term("kaonan", "an", 4, target)));
        Assert.Equal("^gi", RealizesPatternCompiler.Show(RealizesCorpusSource.Term("gipangita", "gi", 0, target)));
        Assert.Equal("^gi$", RealizesPatternCompiler.Show(RealizesCorpusSource.Term("gi", "gi", -1, target)));
        Assert.Equal("kaon", RealizesPatternCompiler.Show(RealizesCorpusSource.Term("pagkaon", "kaon", 3, root)));
        Assert.Equal("on$", RealizesPatternCompiler.Show(RealizesCorpusSource.Term("pagkaon", "on", 5, root)));
    }

    [Fact]
    public void AWordTheGrammarCannotSegmentMakesTheSetIncompleteAndNegationIsRefused()
    {
        var all = Run($"realizes({Suffix}, attested)", ["tikas", "zzz"]).Value!.Realizes!.Single();
        Assert.False(all.Complete);
        Assert.Equal("unsegmentable", Assert.Single(all.Reasons).Code);
        var negated = Run($"not realizes({Suffix}, attested)", ["tikas", "zzz"]);
        Assert.Equal(RefusalCodes.QueryRealizesNegationIncomplete, negated.Refusal!.Code);
    }

    [Fact]
    public void WhenEveryWordParsedAndEveryMatchWasTracedTheSetIsCompleteAndNegationKeepsTheOtherWords()
    {
        var outcome = Run($"not realizes({Suffix}, attested)", ["tikas", "tika", "itkas"]);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(["tika"], outcome.Value!.Rows.Select(row => row.Form));
    }

    // The fixture grammar yields no typed null, so these derive one from the recording.
    private static void Unattribute(JsonObject row, string reason)
    {
        var run = Morpheme(row, 1)["spans"]![0]!.AsObject();
        Spans(row)["unattributed"] = new JsonArray(new JsonObject
        {
            ["segments"] = run["segments"]!.DeepClone(), ["offsets"] = run["offsets"]!.DeepClone(), ["text"] = "s", ["reason"] = reason, ["rule"] = null,
        });
    }

    private static void LoseSpan(JsonObject row)
    {
        Unattribute(row, "span_lost_by_rule");
        var morpheme = Morpheme(row, 1);
        morpheme["spans"] = null;
        morpheme["reason"] = "span_lost_by_rule";
        morpheme["rule"] = "Metathesis";
    }

    [Fact]
    public void ATypedNullSpanLeavesTheWholeWordStandingInAndSaysWhy()
    {
        var index = new RecordedIndex(Derived(0, LoseSpan));
        var set = Run($"realizes({Suffix}, attested)", ["tikas", "tika", "itkas"], index: index).Value!.Realizes!.Single();
        Assert.Contains(set.Forms, form => form is { Form: "tikas", Source: "corpus-parse-whole-word" });
        Assert.Contains(set.Forms, form => form is { Form: "s", Source: "corpus-parse", Words: 1 });
        // The words come from the readings, so a morph without a span still lists its word and the set stays complete.
        Assert.Empty(set.Reasons);
        Assert.True(set.Complete);
        Assert.Equal((1, 1), (set.Parse!.Placed, set.Parse.WholeWord));
        var negated = Run($"not realizes({Suffix}, attested)", ["tikas", "tika", "itkas"], index: new RecordedIndex(Derived(0, LoseSpan)));
        Assert.Equal(["tika"], negated.Value!.Rows.Select(row => row.Form));
    }

    [Fact]
    public void AReadingWithNoSpanAnswerStandsInWholeWithItsTypedReason()
    {
        var index = new RecordedIndex(Derived(0, row => row["analyses"]![0]!["morphSpans"] = null));
        var set = Run($"realizes({Suffix}, attested)", ["tikas", "itkas"], index: index).Value!.Realizes!.Single();
        Assert.Contains(set.Forms, form => form is { Form: "tikas", Source: "corpus-parse-whole-word" });
        Assert.Empty(set.Reasons);
        Assert.True(set.Complete);
    }

    [Fact]
    public void AMorphWithNoSegmentLeftStandsInWhole()
    {
        var index = new RecordedIndex(Derived(0, row =>
        {
            Unattribute(row, "no_morph_owner");
            Morpheme(row, 1)["spans"] = new JsonArray();
        }));
        var set = Run($"realizes({Suffix}, attested)", ["tikas", "itkas"], index: index).Value!.Realizes!.Single();
        Assert.Empty(set.Reasons);
        Assert.True(set.Complete);
    }

    [Fact]
    public void SpansThatDoNotTileTheSurfaceAreAnInconsistencyNotAPiece()
    {
        // The suffix claims two bytes that are not there: the runs overlap, so they cannot spell the surface.
        var index = new RecordedIndex(Derived(0, row =>
        {
            var run = Morpheme(row, 1)["spans"]![0]!.AsObject();
            run["offsets"] = new JsonArray(3, 5);
            run["text"] = "as";
        }));
        var set = Run($"realizes({Suffix}, attested)", ["tikas", "itkas"], index: index).Value!.Realizes!.Single();
        Assert.Contains(set.Forms, form => form is { Form: "tikas", Source: "corpus-parse-whole-word" });
        Assert.Empty(set.Reasons);
        Assert.True(set.Complete);
    }

    [Fact]
    public void ASurfaceThatIsNotTheWordIsAnInconsistencyEvenWhenItsSpansTile()
    {
        var index = new RecordedIndex(Derived(0, row =>
        {
            Spans(row)["surface"] = "tikaz";
            Morpheme(row, 1)["spans"]![0]!["text"] = "z";
        }));
        var set = Run($"realizes({Suffix}, attested)", ["tikas", "itkas"], index: index).Value!.Realizes!.Single();
        Assert.Empty(set.Reasons);
        Assert.Contains(set.Forms, form => form is { Form: "tikas", Source: "corpus-parse-whole-word" });
    }

    [Fact]
    public void ThePieceKeepsTheWordsCaseWhileThespanTextIsLowerCase()
    {
        var index = new RecordedIndex(Derived(0, _ => { }, word: "Tikas"));
        var set = Run($"realizes({RootMsa}, attested)", ["Tikas", "tika", "itkas"], index: index).Value!.Realizes!.Single();
        Assert.Contains(set.Forms, form => form is { Form: "Tika", Source: "corpus-parse" });
        Assert.Contains(set.Forms, form => form is { Form: "tika", Source: "corpus-parse" });
    }

    [Fact]
    public void AnIndexFromAnOlderFormatIsRebuiltNotMisread()
    {
        var cache = Directory.CreateDirectory(Path.Combine(_folder, "cache")).FullName;
        using (var stream = File.Create(Path.Combine(cache, "old.gz")))
        using (var zip = new System.IO.Compression.GZipStream(stream, System.IO.Compression.CompressionLevel.Fastest))
        using (var writer = new StreamWriter(zip))
            writer.Write("motif-realizes-parse-index/v1\ntikas\t0\ta:b,c:d\n");
        using var old = File.OpenRead(Path.Combine(cache, "old.gz"));
        Assert.Null(RealizesParseIndex.Read(old));
        var index = new RecordedIndex();
        var notices = new List<string>();
        Assert.True(Run($"realizes({Suffix}, attested)", ["tikas", "itkas"], index, notices).Succeeded);
        Assert.Equal(1, index.Builds);
        Assert.DoesNotContain(notices, notice => notice.Contains("discarding"));
    }

    [Theory]
    [InlineData("0.40.0", true)]
    [InlineData("0.39.32-dev+abc", true)]
    [InlineData("0.49.0", true)]
    [InlineData("0.50.0", false)]
    [InlineData("unavailable", false)]
    public void OnlyAParserOlderThanTheFirstWithAWordLimitOptionIsRefused(string version, bool refused)
    {
        var refusal = PanGlossInterfaceVersions.BatchVersionRefusal(version);
        Assert.Equal(refused, refusal is not null);
        if (refused) Assert.StartsWith("needs-pangloss-v0.50.0", refusal);
    }

    [Fact]
    public void AnIndexParseStoppedAtALimitIsCountedAndMakesTheSetIncomplete()
    {
        var index = new RecordedIndex(RecordedParse.BatchAnalyses.Replace("\"capped\":false", "\"capped\":true"));
        var set = Run($"realizes({Suffix}, attested)", ["tikas", "itkas"], index: index).Value!.Realizes!.Single();
        Assert.Equal(2, set.Parse!.Capped);
        Assert.Contains(set.Reasons, reason => reason.Code == "parse_stopped");
        Assert.False(set.Complete);
    }

    [Fact]
    public void AWordTheBatchWroteNoLineForCountsAsFailed()
    {
        var index = new RecordedIndex(string.Join("\n", RecordedParse.BatchAnalyses.Split('\n').Take(1)));
        var set = Run($"realizes({Suffix}, attested)", ["tikas", "itkas"], index: index).Value!.Realizes!.Single();
        Assert.Equal((1, 1), (set.Parse!.Failed, set.Parse.WithMorpheme));
        Assert.Contains(set.Reasons, reason => reason.Code == "parse_failed");
    }

    [Fact]
    public void AWordPastTheWordLimitFailsTheIndexBuild()
    {
        var path = Path.Combine(_folder, "not-parsed.jsonl");
        var rows = RecordedParse.BatchAnalyses.Split('\n').Take(1).Append(
            """{"schema":"pangloss.parse-analysis","schemaVersion":1,"index":1,"word":"itkas","elapsedMs":0,"capped":false,"timedOut":false,"invalidShape":false,"analyses":[],"unavailable":[],"notParsed":true}""");
        File.WriteAllText(path, string.Join("\n", rows));

        var exception = Assert.Throws<RealizesIndexException>(
            () => RealizesParseIndex.FromBatch(path, ["tikas", "itkas"], "0.50.0"));

        Assert.Contains("1 word", exception.Message);
        Assert.Contains("--max-words all", exception.Message);
        Assert.Contains("0.50.0", exception.Message);
    }

    [Fact]
    public void TheIndexIsBuiltOnceAndReusedUntilTheGrammarTheCorpusOrThePinnedParserChanges()
    {
        var notices = new List<string>();
        var index = new RecordedIndex();
        string[] words = ["tikas", "tika", "itkas"];
        var where = $"realizes({Suffix}, attested)";
        Assert.True(Run(where, words, index, notices).Value!.Realizes!.Single().Parse!.IndexBuilt);
        var warm = Run(where, words, index, notices).Value!.Realizes!.Single();
        Assert.False(warm.Parse!.IndexBuilt);
        Assert.Equal(1, index.Builds);
        Assert.Single(notices);
        Assert.Contains("building parse index", notices[0]);

        File.WriteAllText(Grammar, "grammar two");
        Run(where, words, index, notices);
        Assert.Equal(2, index.Builds);
        Run(where, [.. words, "zzz"], index, notices);
        Assert.Equal(3, index.Builds);
        var other = new RecordedIndex(identity: "another-build");
        Run(where, [.. words, "zzz"], other, notices);
        Assert.Equal(1, other.Builds);
        Run(where, [.. words, "zzz"], other, notices);
        Assert.Equal(1, other.Builds);
    }

    private sealed class FailingIndex(string message) : IRealizesIndexBuilder
    {
        public string Identity => "failing-build-000001";

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken) =>
            throw new RealizesIndexException(message);
    }

    [Fact]
    public void ABatchThatFailsIsRefusedWithItsErrorOutput()
    {
        var outcome = Run($"realizes({Suffix}, attested)", ["tikas"],
            index: null, builder: new FailingIndex("pangloss batch exited 3 and wrote no analyses. grammar load failed"));
        Assert.Equal(RefusalCodes.QueryRealizesIndexFailed, outcome.Refusal!.Code);
        Assert.Contains("exited 3", outcome.Refusal.Message);
        Assert.Contains("grammar load failed", outcome.Refusal.Facts!["detail"]);
    }

    [Fact]
    public void AMalformedAnalysesLineIsRefusedWithItsLineNumber()
    {
        var lines = RecordedParse.BatchAnalyses.Split('\n');
        var broken = new RecordedIndex(string.Join("\n", lines[0], "{\"word\":", lines[2]));
        var outcome = Run($"realizes({Suffix}, attested)", ["tikas", "itkas"], index: broken);
        Assert.Equal(RefusalCodes.QueryRealizesIndexFailed, outcome.Refusal!.Code);
        Assert.Contains("line 2", outcome.Refusal.Message);
        Assert.Empty(Directory.EnumerateFiles(ScratchCache, "*.gz"));
    }

    private string ScratchCache => Path.Combine(_folder, "cache");

    private static string KeyOf(string grammar, IEnumerable<string> words, IRealizesIndexBuilder builder) =>
        RealizesParseIndexCache.KeyFor(DigestOf(grammar, builder), words, builder.Identity);

    private static string DigestOf(string grammar, IRealizesIndexBuilder builder)
    {
        using var prepared = builder.Prepare(grammar, Path.Combine(Path.GetDirectoryName(grammar)!, "cache"), default);
        return prepared.Digest;
    }

    private string TheOnlyCacheFile() => Assert.Single(Directory.EnumerateFiles(ScratchCache, "*.gz"));

    [Theory]
    [InlineData("truncated")]
    [InlineData("garbage")]
    [InlineData("badrow")]
    public void AnUnreadableCachedIndexIsDeletedAndRebuiltOnceWithANote(string damage)
    {
        var notices = new List<string>();
        var index = new RecordedIndex();
        var where = $"realizes({Suffix}, attested)";
        Run(where, ["tikas", "itkas"], index, notices);
        var file = TheOnlyCacheFile();
        switch (damage)
        {
            case "truncated": File.WriteAllBytes(file, File.ReadAllBytes(file)[..20]); break;
            case "garbage": File.WriteAllText(file, "not a gzip file"); break;
            default:
                using (var stream = File.Create(file))
                using (var zip = new System.IO.Compression.GZipStream(stream, System.IO.Compression.CompressionLevel.Fastest))
                using (var writer = new StreamWriter(zip))
                    writer.Write("motif-realizes-parse-index/v5\n{not json\n");
                break;
        }
        var outcome = Run(where, ["tikas", "itkas"], index, notices);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(2, index.Builds);
        Assert.Single(notices, notice => notice.Contains("discarding the cached parse index"));
        Run(where, ["tikas", "itkas"], index, notices);
        Assert.Equal(2, index.Builds);
    }

    private static void Age(string folder, string prefix, int count)
    {
        Directory.CreateDirectory(folder);
        for (var i = 0; i < count; i++)
        {
            var old = Path.Combine(folder, $"{prefix}-{i:D2}.gz");
            File.WriteAllText(old, "x");
            File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddHours(-20 + i));
        }
    }

    [Fact]
    public void OnlyTheNewestIndexesWithinTheEntryCapAreKept()
    {
        var cache = Path.Combine(_folder, "cache");
        Age(cache, "old", RealizesParseIndexCache.KeepIndexes + 2);
        if (!File.Exists(Grammar)) File.WriteAllText(Grammar, "grammar one");
        RealizesParseIndexCache.GetOrBuild(cache, Grammar, ["tikas", "itkas"], new RecordedIndex(), _ => { }, default);
        var kept = Directory.EnumerateFiles(cache, "*.gz").Select(Path.GetFileName).Order().ToList();
        Assert.Equal(RealizesParseIndexCache.KeepIndexes, kept.Count);
        Assert.DoesNotContain("old-00.gz", kept);
        Assert.Contains($"old-{RealizesParseIndexCache.KeepIndexes + 1:D2}.gz", kept);
    }

    [Fact]
    public void IndexesPastTheByteCapAreEvictedLeastRecentlyUsedFirstAndTheOneJustWrittenStays()
    {
        var cache = Directory.CreateDirectory(Path.Combine(_folder, "bytes")).FullName;
        foreach (var (name, age) in new[] { ("a", -50), ("b", -40), ("c", -30), ("d", -20) })
        {
            var path = Path.Combine(cache, name + ".gz");
            File.WriteAllBytes(path, new byte[100]);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(age));
        }
        var written = Path.Combine(cache, "new.gz");
        File.WriteAllBytes(written, new byte[100]);
        // 300 bytes hold the new file and the two most recently used others.
        RealizesParseIndexCache.Prune(cache, written, keepBytes: 300);
        Assert.Equal(["c.gz", "d.gz", "new.gz"], Directory.EnumerateFiles(cache, "*.gz").Select(Path.GetFileName).Order());
        // A single index over the cap is still kept: the query that built it has to be able to reuse it.
        RealizesParseIndexCache.Prune(cache, written, keepBytes: 10);
        Assert.Equal(["new.gz"], Directory.EnumerateFiles(cache, "*.gz").Select(Path.GetFileName));
    }

    [Fact]
    public void TwinIndexesCountTowardTheSameCapAsTheCorpusIndexes()
    {
        var cache = Directory.CreateDirectory(Path.Combine(_folder, "pool")).FullName;
        var twins = Directory.CreateDirectory(Path.Combine(cache, RealizesParseIndexCache.TwinsFolder)).FullName;
        var older = Path.Combine(twins, "twin.gz");
        File.WriteAllBytes(older, new byte[100]);
        File.SetLastWriteTimeUtc(older, DateTime.UtcNow.AddHours(-5));
        var written = Path.Combine(cache, "new.gz");
        File.WriteAllBytes(written, new byte[100]);
        var newer = Path.Combine(cache, "corpus.gz");
        File.WriteAllBytes(newer, new byte[100]);
        File.SetLastWriteTimeUtc(newer, DateTime.UtcNow.AddHours(-1));
        RealizesParseIndexCache.Prune(cache, written, keepBytes: 200);
        Assert.False(File.Exists(older));
        Assert.True(File.Exists(newer));
        Assert.True(File.Exists(written));
    }

    [Fact]
    public void TheSameGrammarContentReusesTheIndexWhateverTheProjectBytesPathOrTexts()
    {
        var cache = Path.Combine(_folder, "cache");
        var live = Path.Combine(_folder, "live", "g.fwdata");
        var copy = Path.Combine(_folder, "remade", "g-copy.fwdata");
        Directory.CreateDirectory(Path.GetDirectoryName(live)!);
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        // The two files differ in their texts (the bytes after the grammar line) and sit in different places.
        File.WriteAllText(live, "grammar one\ntexts: segment guid 1");
        File.WriteAllText(copy, "grammar one\ntexts: segment guid 2 and a 22nd segment");
        string[] words = ["tikas", "itkas"];
        var index = new GrammarLineIndex();
        RealizesParseIndexCache.GetOrBuild(cache, live, words, index, _ => { }, default);
        var again = RealizesParseIndexCache.GetOrBuild(cache, copy, words, index, _ => { }, default);
        Assert.False(again.Built);
        Assert.Equal(1, index.Builds);
        Assert.Single(Directory.EnumerateFiles(cache, "*.gz"));
    }

    [Fact]
    public void ADifferentGrammarOrWordListOrParserHasADifferentKey()
    {
        var one = Path.Combine(_folder, "one.fwdata");
        var other = Path.Combine(_folder, "two.fwdata");
        File.WriteAllText(one, "grammar one\ntexts");
        File.WriteAllText(other, "grammar one with a changed allomorph\ntexts");
        var index = new GrammarLineIndex();
        string[] words = ["tikas", "itkas"];
        var key = KeyOf(one, words, index);
        Assert.NotEqual(key, KeyOf(other, words, index));
        Assert.NotEqual(key, KeyOf(one, ["tikas"], index));
        Assert.NotEqual(key, KeyOf(one, words, new GrammarLineIndex("another-build-0002")));
        Assert.Equal(key, KeyOf(one, ["itkas", "tikas"], index));
    }

    // Reads the grammar as the first line and the texts as the rest, as the PanGloss import splits them.
    private sealed class GrammarLineIndex(string identity = "recorded-build-0001") : IRealizesIndexBuilder
    {
        public int Builds { get; private set; }

        public string Identity { get; } = identity.PadRight(16, (char)48);

        public PreparedGrammar Prepare(string grammarPath, string cacheRoot, CancellationToken cancellationToken) =>
            new("sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(File.ReadLines(grammarPath).First()))),
                grammarPath, null);

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            Builds++;
            var path = Path.Combine(Directory.CreateTempSubdirectory("recorded-index").FullName, "analyses.jsonl");
            File.WriteAllText(path, RecordedParse.BatchAnalyses);
            return path;
        }
    }

    // Answers each build from a script; a script entry that is null makes that build fail like a crashed parser.
    private sealed class ScriptedIndex(params string?[] recordings) : IRealizesIndexBuilder
    {
        public int Builds { get; private set; }

        public string Identity { get; } = "scripted-build-0001".PadRight(16, (char)48)[..16];

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            var recording = recordings[Math.Min(Builds++, recordings.Length - 1)] ?? throw new RealizesIndexException("pangloss batch exited 1 and wrote no analyses.");
            var path = Path.Combine(Directory.CreateTempSubdirectory("recorded-index").FullName, "analyses.jsonl");
            File.WriteAllText(path, recording);
            return path;
        }
    }

    private IReadOnlyCollection<IndexedWord> StoredWords()
    {
        using var stream = File.OpenRead(TheOnlyCacheFile());
        return [.. RealizesParseIndex.Read(stream)!.Words.Values];
    }

    private static string Without(string word) =>
        string.Join("\n", RecordedParse.BatchAnalyses.Split('\n').Where(line => line.Length > 0 && JsonNode.Parse(line)!["word"]!.GetValue<string>() != word));

    [Fact]
    public void ATimedOutWordIsKeptMarkedAndParsedAgainOnTheNextHitBecauseItsVerdictIsTheLoadOfWhoeverWroteIt()
    {
        var where = $"realizes({Suffix}, attested)";
        var timedOut = RecordedParse.BatchAnalyses.Replace("\"timedOut\":false", "\"timedOut\":true");
        var scripted = new ScriptedIndex(timedOut, RecordedParse.BatchAnalyses);
        var notices = new List<string>();
        var first = Run(where, ["tikas", "itkas"], builder: scripted, notices: notices).Value!.Realizes!.Single();
        Assert.Equal(2, first.Parse!.TimedOut);
        Assert.Contains(first.Reasons, reason => reason.Code == RealizesReasons.ParseStopped);
        Assert.Single(Directory.EnumerateFiles(ScratchCache, "*.gz"));
        Assert.Equal(1, scripted.Builds);
        Assert.Contains(StoredWords(), word => word.Status == IndexedStatus.TimedOut);

        Run(where, ["tikas", "itkas"], builder: scripted, notices: notices);
        Assert.Equal(2, scripted.Builds);
        Assert.Contains(notices, notice => notice.Contains("parsing again the 2 word types"));
        Assert.DoesNotContain(StoredWords(), word => word.Status == IndexedStatus.TimedOut);
        Run(where, ["tikas", "itkas"], builder: scripted);
        Assert.Equal(2, scripted.Builds);
    }

    [Fact]
    public void AWordThatTimesOutAgainIsParsedAgainOnEveryHitAtAnEqualNetAndTheFileIsNotRewritten()
    {
        var where = $"realizes({Suffix}, attested)";
        var scripted = new ScriptedIndex(RecordedParse.BatchAnalyses.Replace("\"timedOut\":false", "\"timedOut\":true"));
        Run(where, ["tikas", "itkas"], builder: scripted);
        var file = TheOnlyCacheFile();
        var stored = File.ReadAllBytes(file);
        Run(where, ["tikas", "itkas"], builder: scripted);
        Run(where, ["tikas", "itkas"], builder: scripted);
        Assert.Equal(3, scripted.Builds);
        Assert.Equal(stored, File.ReadAllBytes(file));
    }

    [Fact]
    public void ACappedWordIsKeptMarkedAndNeverParsedAgain()
    {
        var where = $"realizes({Suffix}, attested)";
        var capped = new RecordedIndex(RecordedParse.BatchAnalyses.Replace("\"capped\":false", "\"capped\":true"), "capped-build-0001");
        Run(where, ["tikas", "itkas"], capped);
        Run(where, ["tikas", "itkas"], capped);
        Assert.Equal(1, capped.Builds);
    }

    [Fact]
    public void AWordTheBatchNeverAnsweredIsParsedAgainOncePerIndexAndTheIndexIsWrittenOnlyWhenOneAnswered()
    {
        var where = $"realizes({Suffix}, attested)";
        var words = new[] { "tikas", "itkas" };
        var unchanged = new ScriptedIndex(Without("itkas"));
        Run(where, words, builder: unchanged);
        var file = TheOnlyCacheFile();
        var stored = File.ReadAllBytes(file);
        var notices = new List<string>();
        Run(where, words, builder: unchanged, notices: notices);
        Assert.Equal(2, unchanged.Builds);
        Assert.Contains(notices, notice => notice.Contains("parsing again the 1 word types"));
        Assert.Equal(stored, File.ReadAllBytes(file));
        Run(where, words, builder: unchanged);
        Assert.Equal(2, unchanged.Builds);
    }

    [Fact]
    public void ARetryThatAnswersTheWordWritesTheIndexBackAndTheNextHitIsAPlainLoad()
    {
        var where = $"realizes({Suffix}, attested)";
        var words = new[] { "tikas", "itkas" };
        var scripted = new ScriptedIndex(Without("itkas"), RecordedParse.BatchAnalyses);
        Run(where, words, builder: scripted);
        Assert.Single(StoredWords(), word => word.Status == IndexedStatus.Failed);
        Run(where, words, builder: scripted);
        Assert.Equal(2, scripted.Builds);
        Assert.DoesNotContain(StoredWords(), word => word.Status == IndexedStatus.Failed);
        Run(where, words, builder: scripted);
        Assert.Equal(2, scripted.Builds);
    }

    [Fact]
    public void AHitWithUnansweredWordsIsServedAsItIsWhenTheRetryFailsOrTheBuildIsBusy()
    {
        var cache = Directory.CreateDirectory(Path.Combine(_folder, "cache")).FullName;
        if (!File.Exists(Grammar)) File.WriteAllText(Grammar, "grammar one");
        string[] words = ["tikas", "itkas"];
        var scripted = new ScriptedIndex(Without("itkas"), null);
        var path = Path.Combine(cache, KeyOf(Grammar, words, scripted));
        RealizesParseIndexCache.GetOrBuild(cache, Grammar, words, scripted, _ => { }, default);
        var failed = RealizesParseIndexCache.GetOrBuild(cache, Grammar, words, scripted, _ => { }, default);
        Assert.Equal(2, scripted.Builds);
        Assert.Equal(IndexedStatus.Failed, failed.Index.Words["itkas"].Status);
        Assert.False(File.Exists(path + ".retried"));

        using var holderProcess = StartHolder();
        try
        {
            using var held = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            File.WriteAllText(path + ".holder", Holder(holderProcess.Id, 1, 2));
            var waiting = new BuildWaiting(TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(5)) { NoWait = true };
            var notices = new List<string>();
            var busy = RealizesParseIndexCache.GetOrBuild(cache, Grammar, words, scripted, notices.Add, default, "Tamil", waiting: waiting);
            Assert.Equal(IndexedStatus.Failed, busy.Index.Words["itkas"].Status);
            Assert.Equal(2, scripted.Builds);
            Assert.Contains(notices, notice => notice.Contains($"pid {holderProcess.Id}") && notice.Contains("1 of 2"));
        }
        finally { holderProcess.Stop(); }
    }

    [Fact]
    public void ACacheHitCountsAsAUseSoThePruneKeepsTheMostRecentlyUsed()
    {
        var index = new RecordedIndex();
        var where = $"realizes({Suffix}, attested)";
        Run(where, ["tikas", "itkas"], index);
        var file = Directory.EnumerateFiles(ScratchCache, "*.gz").Single();
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-5));
        Run(where, ["tikas", "itkas"], index);
        Assert.Equal(1, index.Builds);
        Assert.True(File.GetLastWriteTimeUtc(file) > DateTime.UtcNow.AddMinutes(-5));
    }

    [Fact]
    public void AMorphWithSeveralRunsGivesEachRunItsOwnFormAndTerm()
    {
        // An infix or circumfix morph has several runs; the recording's root is split in two to stand for one.
        var index = new RecordedIndex(Derived(0, row =>
        {
            var runs = Morpheme(row, 0)["spans"]!.AsArray();
            runs.Clear();
            runs.Add(new JsonObject { ["segments"] = new JsonArray(0, 2), ["offsets"] = new JsonArray(0, 2), ["text"] = "ti" });
            runs.Add(new JsonObject { ["segments"] = new JsonArray(2, 4), ["offsets"] = new JsonArray(2, 4), ["text"] = "ka" });
        }));
        var outcome = Run($"realizes({RootMsa}, attested)", ["tikas", "tika"], index: index).Value!;
        var set = outcome.Realizes!.Single();
        Assert.Contains(set.Forms, form => form is { Form: "ti", Source: "corpus-parse" });
        Assert.Contains(set.Forms, form => form is { Form: "ka", Source: "corpus-parse" });
        var labels = outcome.Rows.Single(row => row.Form == "tikas").Realizes!.Single().Forms;
        Assert.Contains("kas$", labels);
        Assert.Contains("^ti", labels);
    }

    [Fact]
    public void APruneThatCannotDeleteOneFileStillRemovesTheRest()
    {
        var cache = Directory.CreateDirectory(Path.Combine(_folder, "prune")).FullName;
        for (var i = 0; i < 12; i++)
        {
            var old = Path.Combine(cache, $"old-{i:D2}.gz");
            File.WriteAllText(old, "x");
            File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddHours(-20 + i));
        }
        var stale = Path.Combine(cache, "stale.tmp");
        File.WriteAllText(stale, "x");
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddDays(-3));
        var current = Path.Combine(cache, "current.gz");
        File.WriteAllText(current, "x");
        RealizesParseIndexCache.Prune(cache, current, file =>
        {
            if (file.Name == "old-00.gz") throw new IOException("in use by another process");
            file.Delete();
        }, keep: 8);
        var kept = Directory.EnumerateFiles(cache).Select(Path.GetFileName).Order().ToList();
        Assert.Contains("old-00.gz", kept);
        Assert.DoesNotContain("old-01.gz", kept);
        Assert.DoesNotContain("stale.tmp", kept);
        Assert.Contains("current.gz", kept);
    }

    [Fact]
    public void AnotherProcessBuildingTheSameIndexMakesThisOneWaitNotBuild()
    {
        var cache = Directory.CreateDirectory(Path.Combine(_folder, "cache")).FullName;
        if (!File.Exists(Grammar)) File.WriteAllText(Grammar, "grammar one");
        var index = new RecordedIndex();
        string[] words = ["tikas", "itkas"];
        var path = Path.Combine(cache, KeyOf(Grammar, words, index));
        using var held = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using var gave = new CancellationTokenSource(TimeSpan.FromMilliseconds(800));
        var notices = new List<string>();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            RealizesParseIndexCache.GetOrBuild(cache, Grammar, words, index, notices.Add, gave.Token));
        Assert.Equal(0, index.Builds);
        Assert.Contains(notices, notice => notice.Contains("another query is building"));
    }

    private static string Holder(int pid, int done, int total, string? project = "Tamil") =>
        System.Text.Json.JsonSerializer.Serialize(new BuildLock.Holder(pid, "motif query --where x", project, "g", new DateTime(2026, 11, 30, 9, 0, 0, DateTimeKind.Utc), done, total,
            DateTime.UtcNow.AddSeconds(-42)));

    private static int DeadPid()
    {
        using var finished = TestChildren.Start(new ProcessStartInfo(HostPlatform.IsWindows ? "cmd" : "sh", HostPlatform.IsWindows ? "/c exit 0" : "-c true") { UseShellExecute = false });
        Wait.Bound(finished.Exited, "the dead-pid probe to exit", TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
        return finished.Id;
    }

    private static TestChild StartHolder() =>
        TestChildren.Start(new ProcessStartInfo(HostPlatform.IsWindows ? "ping" : "sleep", HostPlatform.IsWindows ? "-n 60 127.0.0.1" : "60") { UseShellExecute = false });

    [Fact]
    public void AWaiterIsToldWhoHoldsTheBuildHowFarItIsAndWhereItStands()
    {
        var cache = Directory.CreateDirectory(Path.Combine(_folder, "cache")).FullName;
        if (!File.Exists(Grammar)) File.WriteAllText(Grammar, "grammar one");
        var index = new RecordedIndex();
        string[] words = ["tikas", "itkas"];
        var path = Path.Combine(cache, KeyOf(Grammar, words, index));
        using var holderProcess = StartHolder();
        try
        {
            using var held = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            File.WriteAllText(path + ".holder", Holder(holderProcess.Id, 120, 5000));
            using var gave = new CancellationTokenSource();
            var notices = new List<string>();
            // The wait ends when the second notice has been heard, so the test depends on the count and not on the clock.
            void Hear(string notice)
            {
                notices.Add(notice);
                if (notices.Count >= 2) gave.Cancel();
            }
            Assert.ThrowsAny<OperationCanceledException>(() =>
                RealizesParseIndexCache.GetOrBuild(cache, Grammar, words, index, Hear, gave.Token, "Tamil",
                    waiting: new BuildWaiting(TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(5))));
            var waiting = notices.Where(notice => notice.Contains("another query is building")).ToList();
            Assert.Equal(2, waiting.Count);
            Assert.All(waiting, notice =>
            {
                Assert.Contains($"pid {holderProcess.Id}", notice);
                Assert.Contains("motif query --where x", notice);
                Assert.Contains("project Tamil", notice);
                Assert.Contains("2026-11-30 09:00:00Z", notice);
                Assert.Contains("120 of 5000 word types parsed, last reported 4", notice);
                Assert.Contains("s ago", notice);
                Assert.Contains("you are waiting 1 of 1", notice);
            });
            Assert.Equal(0, index.Builds);
        }
        finally { holderProcess.Stop(); }
    }

    [Theory]
    [InlineData(false, 30, "Retry when it finishes.")]
    [InlineData(true, 2, "Nothing is wrong: the parser is in use. Try again later.")]
    public void AWaiterIsRefusedOnceAnotherQuerysBuildOutlastsItsPatience(bool mcpCall, int minutes, string advice)
    {
        using var waiter = mcpCall ? PanGlossSlotWait.WaitAsMcpCall() : null;
        var refusal = RefusedWaiter((lane, _) => lane.Advance(TimeSpan.FromMinutes(minutes) + TimeSpan.FromSeconds(1)));

        Assert.Contains($"after {minutes * 60 + 1} s: ", refusal.Message);
        Assert.EndsWith(advice, refusal.Message);
    }

    [Fact]
    public void ACallersWaitTimeoutAlsoBoundsTheWaitForAnIndexBuild()
    {
        using var scope = PanGlossSlotWait.Begin("trial before-assess", "/work/a.fwdata", TimeSpan.Zero);

        var refusal = RefusedWaiter((_, _) => { });

        Assert.Contains("raise --wait-timeout-ms", refusal.Message);
    }

    [Theory]
    [InlineData("motif query", "/opt/motif/motif.dll", "query", "--project", "/home/a/Tamil.fwdata")]
    [InlineData("motif", "/opt/motif/motif.dll", "/home/a/Tamil.fwdata")]
    [InlineData("motif-worker", "/opt/motif/motif-worker.dll", "--root", "/home/a")]
    public void ABuildHolderIsNamedByItsKindOfRunAlone(string kind, string program, params string[] rest) =>
        Assert.Equal(kind, BuildLock.KindOfRun([program, .. rest]));

    private QueryRefusalException RefusedWaiter(Action<SteppedWaitLane, string> onNotice)
    {
        var cache = Directory.CreateDirectory(Path.Combine(_folder, "cache")).FullName;
        if (!File.Exists(Grammar)) File.WriteAllText(Grammar, "grammar one");
        var index = new RecordedIndex();
        string[] words = ["tikas", "itkas"];
        var path = Path.Combine(cache, KeyOf(Grammar, words, index));
        using var holderProcess = StartHolder();
        try
        {
            using var held = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            File.WriteAllText(path + ".holder", Holder(holderProcess.Id, 120, 5000, "/home/a/Tamil.fwdata"));
            using var lane = new SteppedWaitLane();
            using var installed = TimingLanes.Use(lane);
            using var guard = new CancellationTokenSource(Wait.Default);

            var refusal = Assert.Throws<QueryRefusalException>(() =>
                RealizesParseIndexCache.GetOrBuild(cache, Grammar, words, index,
                    notice => { if (notice.Contains("another query is building")) onNotice(lane, notice); },
                    guard.Token, "Tamil",
                    waiting: BuildWaiting.Default with { PollEvery = TimeSpan.FromMilliseconds(5) }));

            Assert.Equal(RefusalCodes.QueryParseIndexBusy, refusal.Refusal.Code);
            Assert.Contains($"pid {holderProcess.Id}", refusal.Message);
            Assert.Contains("project Tamil,", refusal.Message);
            Assert.DoesNotContain("/home/a", refusal.Message);
            Assert.Equal(0, index.Builds);
            return refusal;
        }
        finally { holderProcess.Stop(); }
    }

    [Fact]
    public void ANoWaitQueryRefusesNamingTheHolderAndIgnoresADeadHoldersFile()
    {
        var cache = Directory.CreateDirectory(Path.Combine(_folder, "cache")).FullName;
        if (!File.Exists(Grammar)) File.WriteAllText(Grammar, "grammar one");
        var index = new RecordedIndex();
        string[] words = ["tikas", "itkas"];
        var path = Path.Combine(cache, KeyOf(Grammar, words, index));
        using var holderProcess = StartHolder();
        try
        {
            using var held = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var waiting = new BuildWaiting(TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(5)) { NoWait = true };
            Func<QueryRefusalException> ask = () => Assert.Throws<QueryRefusalException>(() =>
                RealizesParseIndexCache.GetOrBuild(cache, Grammar, words, index, _ => { }, default, "Tamil", waiting: waiting));
            // A crashed holder's file, read before the new owner publishes, is not the owner.
            File.WriteAllText(path + ".holder", Holder(DeadPid(), 7, 5000));
            var early = ask();
            Assert.Equal(RefusalCodes.QueryParseIndexBusy, early.Refusal.Code);
            Assert.DoesNotContain("7 of 5000", early.Message);
            File.WriteAllText(path + ".holder", Holder(holderProcess.Id, 120, 5000));
            var refusal = ask();
            Assert.Equal(RefusalCodes.QueryParseIndexBusy, refusal.Refusal.Code);
            Assert.Contains($"pid {holderProcess.Id}", refusal.Message);
            Assert.Contains("motif query --where x", refusal.Message);
            Assert.Contains("120 of 5000 word types parsed", refusal.Message);
            Assert.Contains("--no-wait", refusal.Message);
            Assert.Equal(0, index.Builds);
        }
        finally { holderProcess.Stop(); }
    }

    [Fact]
    public void OnlyALockHeldByAnotherProcessIsAWaitAndAnyOtherFailureRefusesAtOnce()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_folder, "locks")).FullName;
        var path = Path.Combine(folder, "x.lock");
        using var held = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var contention = Assert.ThrowsAny<IOException>(() => new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
        Assert.True(BuildLock.IsLockHeld(contention), "contention on a held lock is the wait: " + contention.HResult);
        // A cache folder that is gone is not "another query is building": the real error comes back without waiting.
        var missing = Path.Combine(_folder, "gone", "x.gz");
        var notices = new List<string>();
        var error = Assert.Throws<RealizesIndexException>(() => BuildLock.Acquire(missing, "g", null, 1, notices.Add, BuildWaiting.Default, default));
        Assert.Contains("x.gz.lock", error.Message);
        Assert.Empty(notices);
    }

    [Fact]
    public void PruneNeverDeletesAnOldLockThatIsStillHeld()
    {
        var cache = Directory.CreateDirectory(Path.Combine(_folder, "prune-locks")).FullName;
        var heldPath = Path.Combine(cache, "held.gz.lock");
        var freePath = Path.Combine(cache, "free.gz.lock");
        File.WriteAllText(freePath, "");
        using var held = new FileStream(heldPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        foreach (var path in new[] { heldPath, freePath }) File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-3));
        RealizesParseIndexCache.Prune(cache, Path.Combine(cache, "current.gz"));
        Assert.True(File.Exists(heldPath));
        Assert.False(File.Exists(freePath));
    }

    [Fact]
    public void ABuildFolderWhoseOwnerIsGoneIsSweptAndALiveOwnersIsKept()
    {
        var temp = Directory.CreateDirectory(Path.Combine(_folder, "temp")).FullName;
        var gone = Directory.CreateDirectory(Path.Combine(temp, $"{PanGlossIndexBuilder.WorkFolderPrefix}{DeadPid()}-aaaa")).FullName;
        var mine = Directory.CreateDirectory(Path.Combine(temp, $"{PanGlossIndexBuilder.WorkFolderPrefix}{Environment.ProcessId}-bbbb")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(temp, "unrelated")).FullName;
        PanGlossIndexBuilder.SweepAbandoned(temp);
        Assert.False(Directory.Exists(gone));
        Assert.True(Directory.Exists(mine));
        Assert.True(Directory.Exists(other));
    }

    [Fact]
    public void SweepStaleFoldersRemovesDeadOwnerFoldersFromTempAndMemory()
    {
        var temp = Directory.CreateDirectory(Path.Combine(_folder, "temp-sweep")).FullName;
        var tempGone = Directory.CreateDirectory(
            Path.Combine(temp, $"{PanGlossIndexBuilder.WorkFolderPrefix}{DeadPid()}-cccc")).FullName;
        var memory = Directory.CreateDirectory(Path.Combine(_folder, "ram-sweep")).FullName;
        var memoryGone = Directory.CreateDirectory(Path.Combine(memory, Guid.NewGuid().ToString("N"))).FullName;
        File.WriteAllText(memoryGone + ScratchCopies.OwnerSuffix,
            $"motif-scratch-owner 1\n{Environment.MachineName}\n{DeadPid()}\n1\ndiscarded-batch\nend\n");
        if (!HostPlatform.IsWindows)
            File.SetUnixFileMode(memory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        using (MachineScope.UseTempRoot(temp))
        using (RamScratch.Use(memory, capBytes: 1))
            PanGlossIndexBuilder.SweepStaleFolders();

        Assert.False(Directory.Exists(tempGone));
        Assert.False(Directory.Exists(memoryGone));
    }

    [Fact]
    public void AGrammarFindsItsIndexForTheRealizesNeighbours()
    {
        var cache = Path.Combine(_folder, "cache");
        if (!File.Exists(Grammar)) File.WriteAllText(Grammar, "grammar one");
        string[] words = ["tikas", "itkas"];
        var index = new RecordedIndex();
        RealizesParseIndexCache.GetOrBuild(cache, Grammar, words, index, _ => { }, default);
        Assert.NotNull(RealizesParseIndexCache.TryLoad(cache, Grammar, words, index, default));
    }

    [Fact]
    public void ALockWhoseHolderDiedIsTakenOverWithANotice()
    {
        var cache = Path.Combine(_folder, "cache");
        Directory.CreateDirectory(cache);
        if (!File.Exists(Grammar)) File.WriteAllText(Grammar, "grammar one");
        var index = new RecordedIndex();
        string[] words = ["tikas", "itkas"];
        var path = Path.Combine(cache, KeyOf(Grammar, words, index));
        var gone = DeadPid();
        File.WriteAllText(path + ".lock", "");
        File.WriteAllText(path + ".holder", Holder(gone, 10, 100));
        var notices = new List<string>();
        RealizesParseIndexCache.GetOrBuild(cache, Grammar, words, index, notices.Add, default);
        Assert.Equal(1, index.Builds);
        Assert.Single(notices, notice => notice.Contains("taking over") && notice.Contains($"pid {gone}"));
        Assert.False(File.Exists(path + ".holder"), "the holder file goes when the build ends");
    }

    private sealed class WatchingIndex(string holderPath) : IRealizesIndexBuilder
    {
        public string? Seen { get; private set; }

        public string Identity { get; } = "watching-build-0001".PadRight(16, '0');

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            progress!(7, words.Count);
            Seen = File.ReadAllText(holderPath);
            var path = Path.Combine(Directory.CreateTempSubdirectory("recorded-index").FullName, "analyses.jsonl");
            File.WriteAllText(path, RecordedParse.BatchAnalyses);
            return path;
        }
    }

    [Fact]
    public void TheHolderPublishesItsPidProjectAndProgressWhileItBuilds()
    {
        var cache = Path.Combine(_folder, "cache");
        if (!File.Exists(Grammar)) File.WriteAllText(Grammar, "grammar one");
        string[] words = ["tikas", "itkas"];
        var index = new WatchingIndex("");
        var holderPath = Path.Combine(cache, KeyOf(Grammar, words, index)) + ".holder";
        var watching = new WatchingIndex(holderPath);
        RealizesParseIndexCache.GetOrBuild(cache, Grammar, words, watching, _ => { }, default, "Swahili");
        JsonAssert.HasMember(watching.Seen!, "Pid", Environment.ProcessId);
        JsonAssert.HasMember(watching.Seen!, "Project", "Swahili");
        JsonAssert.HasMember(watching.Seen!, "Done", 7);
        JsonAssert.HasMember(watching.Seen!, "Total", 2);
    }

    [Fact]
    public void AWordTheSecondPassAnsweredTakesThatAnswerAndTheOthersKeepTheFirst()
    {
        static string Line(string word, string capped) =>
            $$"""{"schema":"pangloss.parse-analysis","schemaVersion":1,"word":"{{word}}","capped":{{capped}},"analyses":[]}""" + "\n";
        var path = Path.Combine(_folder, "analyses.jsonl");
        File.WriteAllText(path, Line("tika", "true") + Line("tikas", "false") + Line("itkas", "true"));
        Directory.CreateDirectory(Path.GetDirectoryName(PanGlossIndexBuilder.SecondPassAnalyses(path))!);
        File.WriteAllText(PanGlossIndexBuilder.SecondPassAnalyses(path), Line("tika", "false"));
        var index = RealizesParseIndex.FromBatch(path, ["tika", "tikas", "itkas"]);
        Assert.Equal([IndexedStatus.Ok, IndexedStatus.Ok, IndexedStatus.Capped],
            new[] { "tika", "tikas", "itkas" }.Select(word => index.Words[word].Status));
    }

    [Fact]
    public void AnIndexReadsBackAsItWasWritten()
    {
        var path = Path.Combine(_folder, "analyses.jsonl");
        File.WriteAllText(path, RecordedParse.BatchAnalyses);
        var index = RealizesParseIndex.FromBatch(path, ["tikas", "tika", "itkas", "zzz", "gone"]);
        using var stream = new MemoryStream();
        index.Write(stream);
        var back = RealizesParseIndex.Read(new MemoryStream(stream.ToArray()))!;
        Assert.Equal(index.Words.Keys.Order(), back.Words.Keys.Order());
        Assert.Equal(IndexedStatus.Unsegmentable, back.Words["zzz"].Status);
        Assert.Equal(IndexedStatus.Failed, back.Words["gone"].Status);
        Assert.Same(back.Words["tikas"], back.Get("tikas"));
        Assert.Null(back.Get("never-indexed"));
        var tikas = Assert.Single(back.Words["tikas"].Analyses);
        Assert.Equal("tikas", tikas.Surface);
        Assert.Null(tikas.Problem);
        Assert.Equal([new IndexedMorph("573d0f58-2271-409c-ba66-dac1d356373a", "568c4482-a8ab-46c5-8434-beadf5fcd625", [new IndexedRun(0, "tika")]),
            new IndexedMorph("99bbd021-3a3c-4a01-85ce-d419bd3fb849", "26438485-59b3-4166-9401-f767251e5508", [new IndexedRun(4, "s")])], tikas.Morphs, MorphComparer.Instance);
    }

    private sealed class MorphComparer : IEqualityComparer<IndexedMorph>
    {
        public static readonly MorphComparer Instance = new();

        public bool Equals(IndexedMorph? x, IndexedMorph? y) =>
            x!.Form == y!.Form && x.Msa == y.Msa && x.Reason == y.Reason && (x.Runs ?? []).SequenceEqual(y.Runs ?? []);

        public int GetHashCode(IndexedMorph morph) => morph.Form.GetHashCode();
    }

    [Fact]
    public void ANameWithoutAProjectIsRefusedBecauseOnlyALexiconCanResolveIt()
    {
        var outcome = Run("realizes(sfx:-s, attested)", ["tikas"]);
        Assert.Equal(RefusalCodes.QueryRealizesNeedsProject, outcome.Refusal!.Code);
        Assert.Equal("--project", outcome.Refusal.Facts!["flag"]);
    }

    [Fact]
    public void AParseFileWhoseLastLineHasNoNewlineIsReadAndACutOffJsonLineFailsLoudly()
    {
        var lines = RecordedParse.BatchAnalyses.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var withoutTrailingNewline = Path.Combine(_folder, "no-newline.jsonl");
        File.WriteAllText(withoutTrailingNewline, string.Join("\n", lines));

        var index = RealizesParseIndex.FromBatch(withoutTrailingNewline, ["tikas", "tika", "itkas", "zzz"]);
        Assert.Equal(IndexedStatus.Ok, index.Words["tikas"].Status);
        Assert.Equal(IndexedStatus.Unsegmentable, index.Words["zzz"].Status);

        var cutOff = Path.Combine(_folder, "cut-off.jsonl");
        var truncated = lines[^1][..(lines[^1].Length / 2)];
        File.WriteAllText(cutOff, string.Join("\n", lines[..^1]) + "\n" + truncated);

        var error = Assert.Throws<RealizesIndexException>(() =>
            RealizesParseIndex.FromBatch(cutOff, ["tikas", "tika", "itkas", "zzz"]));
        Assert.Contains($"line {lines.Length}", error.Message, StringComparison.Ordinal);
        Assert.Contains("malformed", error.Message, StringComparison.Ordinal);
    }
}
