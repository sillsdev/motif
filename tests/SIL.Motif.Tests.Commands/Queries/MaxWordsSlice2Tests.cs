using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Screen;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.PanGloss;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Trait("MotifTestLevel", "Unit")]
public sealed class MaxWordsSlice2Tests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("motif-maxwords-s2-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_folder, true); }
        catch (DirectoryNotFoundException) { }
        catch (IOException) { }
    }

    private static string Guid(string text) => new System.Guid(MD5.HashData(Encoding.UTF8.GetBytes(text))).ToString("D");

    private static string Line(string word, params string[][] readings)
    {
        var analyses = new JsonArray();
        foreach (var reading in readings)
        {
            var morphs = new JsonArray();
            foreach (var text in reading)
                morphs.Add(new JsonObject { ["form"] = Guid("f" + text), ["msa"] = Guid("m" + text), ["inflType"] = null, ["guessedString"] = null });
            analyses.Add(new JsonObject { ["morphs"] = morphs });
        }
        return new JsonObject
        {
            ["schema"] = "pangloss.parse-analysis", ["schemaVersion"] = 1, ["index"] = 0, ["word"] = word, ["elapsedMs"] = 0,
            ["capped"] = false, ["timedOut"] = false, ["invalidShape"] = false, ["analyses"] = analyses, ["unavailable"] = new JsonArray(),
        }.ToJsonString();
    }

    private sealed class RecordingBuilder : IRealizesIndexBuilder
    {
        public string Identity { get; } = "maxwords-s2".PadRight(16, '0');
        public bool CanBuild => true;
        public List<IReadOnlyList<string>> Batches { get; } = [];
        public bool PrepareCalled { get; private set; }

        public PreparedGrammar Prepare(string grammarPath, string cacheRoot, CancellationToken cancellationToken)
        {
            PrepareCalled = true;
            return new PreparedGrammar(BatchInvocationEvidence.DigestSource(grammarPath), grammarPath, null);
        }

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            Batches.Add([.. words]);
            var path = Path.Combine(Directory.CreateTempSubdirectory("recorded-maxwords-s2-").FullName, "analyses.jsonl");
            File.WriteAllLines(path, words.Select(w => Line(w, ["stem"])));
            return path;
        }
    }

    [Fact]
    public void TryPeekIsStrictlyReadOnlyAndNeverCallsPrepareTouchesMtimeOrDeletesCorruptCache()
    {
        var cacheRoot = Path.Combine(_folder, "cache");
        Directory.CreateDirectory(cacheRoot);
        var grammarPath = Path.Combine(_folder, "sample.fwdata");
        File.WriteAllText(grammarPath, "fake-fwdata-bytes");
        var words = new[] { "alpha", "beta" };

        // 1. TryPeek must not call Prepare (which would invoke pangloss import --digest).
        var spyBuilder = new RecordingBuilder();
        var miss = RealizesParseIndexCache.TryPeek(cacheRoot, grammarPath, words, spyBuilder, CancellationToken.None);
        Assert.Null(miss);
        Assert.False(spyBuilder.PrepareCalled);

        // 2. TryPeek on PanGlossIndexBuilder with an uncached .fwdata must not spawn the executable.
        var markerPath = Path.Combine(_folder, "spawned.marker");
        var fakeExe = Path.Combine(_folder, "fake-pangloss");
        File.WriteAllText(fakeExe, $"#!/bin/sh\necho spawned > \"{markerPath}\"\nexit 1\n");
        if (!SIL.Motif.Host.Platform.HostPlatform.IsWindows)
            File.SetUnixFileMode(fakeExe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var pgBuilder = new PanGlossIndexBuilder(fakeExe, new ParseLimitsUsed(ParserWorkLimit.Default, null, "test"));
        Assert.Null(RealizesParseIndexCache.TryPeek(cacheRoot, grammarPath, words, pgBuilder, CancellationToken.None));
        Assert.False(File.Exists(markerPath));

        // 3. Valid cached index hit must NOT update the .gz file's mtime.
        var built = RealizesParseIndexCache.GetOrBuild(cacheRoot, grammarPath, words, spyBuilder, static _ => { }, CancellationToken.None);
        Assert.True(built.Built);
        var gzFile = Assert.Single(Directory.GetFiles(cacheRoot, "*.gz"));
        var oldTime = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(gzFile, oldTime);
        var peeked = RealizesParseIndexCache.TryPeek(cacheRoot, grammarPath, words, spyBuilder, CancellationToken.None);
        Assert.NotNull(peeked);
        Assert.Equal(oldTime, File.GetLastWriteTimeUtc(gzFile));

        // 4. Corrupt cached index must NOT be deleted by TryPeek.
        File.WriteAllBytes(gzFile, [1, 2, 3, 4]);
        File.SetLastWriteTimeUtc(gzFile, oldTime);
        Assert.Null(RealizesParseIndexCache.TryPeek(cacheRoot, grammarPath, words, spyBuilder, CancellationToken.None));
        Assert.True(File.Exists(gzFile));
        Assert.Equal(oldTime, File.GetLastWriteTimeUtc(gzFile));

        // 5. GrammarDigestMemo.Peek must NOT touch the .grammar-digest file's mtime.
        var identity = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var digest = "sha256:" + new string('a', 64);
        GrammarDigestMemo.Write(cacheRoot, identity, digest);
        var memoFile = Path.Combine(cacheRoot, identity + GrammarDigestMemo.Extension);
        File.SetLastWriteTimeUtc(memoFile, oldTime);
        Assert.Equal(digest, GrammarDigestMemo.Peek(cacheRoot, identity));
        Assert.Equal(oldTime, File.GetLastWriteTimeUtc(memoFile));
    }

    [Fact]
    public void TierBOrdersAddedMorphemeUnparsedFirstAndRuleOrRemovalParsedFirst()
    {
        var candidates = new (string Word, long Frequency)[]
        {
            ("parsed_match", 100),
            ("unparsed_match", 10),
            ("other_high", 999),
        };
        var matched = new HashSet<string>(["parsed_match", "unparsed_match"], StringComparer.Ordinal);
        var parsed = new HashSet<string>(["parsed_match"], StringComparer.Ordinal);

        var added = WordBudgetSelector.Select(
            candidates, new MaxWordsLimit(1),
            changedMatch: matched, changeBias: WordBudgetChangeBias.UnparsedFirst, currentlyParsed: parsed);
        Assert.Equal(["unparsed_match"], added.Selected);

        var ruleOrRemoval = WordBudgetSelector.Select(
            candidates, new MaxWordsLimit(1),
            changedMatch: matched, changeBias: WordBudgetChangeBias.ParsedFirst, currentlyParsed: parsed);
        Assert.Equal(["parsed_match"], ruleOrRemoval.Selected);
    }

    [Fact]
    public void WordBudgetChangeHintsExtractsChangedFormAndBiasFromOperations()
    {
        var addOp = new OperationEnvelope(
            CanonicalId.Mint("op/"),
            "grammar/moAffixAllomorph/create",
            target: null,
            after: JsonDocument.Parse("{\"form\":\"-ka\"}").RootElement.Clone(),
            rationale: "add affix allomorph");
        var addHints = WordBudgetChangeHints.From([addOp], ["makaform", "totoform"]);
        Assert.Equal(WordBudgetChangeBias.UnparsedFirst, addHints.Bias);
        Assert.NotNull(addHints.ChangedMatch);
        Assert.Contains("makaform", addHints.ChangedMatch!);
        Assert.DoesNotContain("totoform", addHints.ChangedMatch!);

        var envRestrictOp = new OperationEnvelope(
            CanonicalId.Mint("op/"),
            "grammar/moAffixAllomorph/addRefPhoneEnv",
            target: null,
            after: JsonDocument.Parse("{\"form\":\"to\"}").RootElement.Clone(),
            rationale: "restrict environment");
        var envHints = WordBudgetChangeHints.From([envRestrictOp], ["makaform", "totoform"]);
        Assert.Equal(WordBudgetChangeBias.ParsedFirst, envHints.Bias);
        Assert.NotNull(envHints.ChangedMatch);
        Assert.Contains("totoform", envHints.ChangedMatch!);
        Assert.DoesNotContain("makaform", envHints.ChangedMatch!);

        foreach (var parsedFirstKind in new[]
                 {
                     "grammar/moAffixAllomorph/addRefPosition",
                     "grammar/moMorphAdhocProhib/add",
                     "grammar/phNCFeatures/create",
                     "grammar/phNCSegments/add",
                     "grammar/phRegularRule/create",
                     "lexical/lexEntry/delete",
                 })
        {
            var op = new OperationEnvelope(
                CanonicalId.Mint("op/"),
                parsedFirstKind,
                target: null,
                after: JsonDocument.Parse("{\"form\":\"to\"}").RootElement.Clone(),
                rationale: "rule or constraint");
            Assert.Equal(WordBudgetChangeBias.ParsedFirst, WordBudgetChangeHints.From([op], ["totoform"]).Bias);
        }

        foreach (var unparsedFirstKind in new[]
                 {
                     "lexical/lexEntry/create",
                     "grammar/moStemAllomorph/create",
                     "grammar/moForm/create",
                 })
        {
            var op = new OperationEnvelope(
                CanonicalId.Mint("op/"),
                unparsedFirstKind,
                target: null,
                after: JsonDocument.Parse("{\"form\":\"-ka\"}").RootElement.Clone(),
                rationale: "add morpheme");
            Assert.Equal(WordBudgetChangeBias.UnparsedFirst, WordBudgetChangeHints.From([op], ["makaform"]).Bias);
        }
    }

    [Fact]
    public void MarkedScreenMergeSetsScreenDiffersAndSelectorRanksTierCBeforeTierDAndE()
    {
        var words = new[] { "diff_word", "same_word" };
        var before = new[]
        {
            new PanGlossScreenRow(0, "diff_word", ScreenOutcomes.Yes, null, MarkedAnswers.Maybe, ["q1"], null),
            new PanGlossScreenRow(1, "same_word", ScreenOutcomes.Yes, null, MarkedAnswers.Maybe, ["q1"], null),
        };
        var after = new[]
        {
            new PanGlossScreenRow(0, "diff_word", ScreenOutcomes.No, null, MarkedAnswers.No, [], null),
            new PanGlossScreenRow(1, "same_word", ScreenOutcomes.Yes, null, MarkedAnswers.Maybe, ["q1"], null),
        };

        var merged = MarkedScreenSource.Merge(words, before, after);
        Assert.True(merged[0].ScreenDiffers);
        Assert.False(merged[1].ScreenDiffers);

        var corpusPath = Path.Combine(_folder, "words.tsv");
        File.WriteAllLines(corpusPath,
        [
            "diff_word\t1",
            "ambig_word\t10",
            "freq_word\t999",
        ]);
        var grammarPath = Path.Combine(_folder, "g.fwdata");
        File.WriteAllText(grammarPath, "grammar");
        var builder = new RecordingBuilder();

        var outcome = CorpusQueryCommand.Forms(
            new CorpusFormsRequest(corpusPath, Where: "form exists", GrammarPath: grammarPath, Limit: 50)
            {
                ReadParse = true,
                MaxWords = "1",
                ScreenDiffers = new HashSet<string>(["diff_word"], StringComparer.Ordinal),
            },
            Actor.Person("test"), null, CancellationToken.None, indexBuilder: builder, cacheRoot: Path.Combine(_folder, "c2"));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(["diff_word"], Assert.Single(builder.Batches));
    }
}
