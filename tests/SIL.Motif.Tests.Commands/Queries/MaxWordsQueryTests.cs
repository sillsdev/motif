using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.Config;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Trait("MotifTestLevel", "Unit")]
public sealed class MaxWordsQueryTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("motif-maxwords-query-").FullName;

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
        public string Identity { get; } = "maxwords-test".PadRight(16, '0');
        public bool CanBuild => true;
        public List<IReadOnlyList<string>> Batches { get; } = [];

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            Batches.Add([.. words]);
            var path = Path.Combine(Directory.CreateTempSubdirectory("recorded-maxwords-").FullName, "analyses.jsonl");
            File.WriteAllLines(path, words.Select(w => Line(w, ["stem"])));
            return path;
        }
    }

    [Fact]
    public void SelectorAlwaysIncludesAllExplicitWordsEvenWhenCountExceedsLimit()
    {
        var candidates = Enumerable.Range(0, 10).Select(i => ($"w{i}", (long)(100 - i))).ToArray();
        var explicitWords = new HashSet<string>(["w5", "w6", "w7", "w8", "w9"], StringComparer.Ordinal);

        var result = WordBudgetSelector.Select(candidates, new MaxWordsLimit(3), explicitWords: explicitWords, seed: 42);

        Assert.Equal(5, result.Selected.Count);
        Assert.Equal(5, result.ExplicitCount);
        foreach (var word in explicitWords)
            Assert.Contains(word, result.Selected);
        Assert.Equal(5, result.NotParsed.Count);
        Assert.True(result.IsLimited);
    }

    [Fact]
    public void SelectorOrdersScreenDiffersThenAmbiguousThenHalfFreqHalfRandom()
    {
        var candidates = Enumerable.Range(1, 20)
            .Select(i => ($"w{i:00}", (long)i))
            .ToArray();
        var screenDiffers = new HashSet<string>(["w01"], StringComparer.Ordinal);
        var ambiguous = new HashSet<string>(["w02"], StringComparer.Ordinal);

        var result = WordBudgetSelector.Select(
            candidates, new MaxWordsLimit(6), screenDiffers: screenDiffers, ambiguous: ambiguous, seed: 7);

        Assert.Equal(6, result.Selected.Count);
        Assert.Contains("w01", result.Selected); // (c)
        Assert.Contains("w02", result.Selected); // (d)
        // remaining = 4 -> top 2 by frequency (w20, w19) + 2 random
        Assert.Contains("w20", result.Selected);
        Assert.Contains("w19", result.Selected);
        Assert.Equal(14, result.NotParsed.Count);
    }

    [Fact]
    public void SelectorFreeWordsCostNothingTowardBudget()
    {
        var candidates = Enumerable.Range(0, 10).Select(i => ($"w{i}", (long)(100 - i))).ToArray();
        var freeWords = new HashSet<string>(["w0", "w1", "w2", "w3"], StringComparer.Ordinal);

        var result = WordBudgetSelector.Select(candidates, new MaxWordsLimit(2), freeWords: freeWords, seed: 1);

        Assert.Equal(6, result.Selected.Count);
        Assert.Equal(4, result.FreeCount);
        Assert.Equal(4, result.NotParsed.Count);
    }

    [Fact]
    public void TwoRunsWithSameSeedChooseExactSameSampleWords()
    {
        var candidates = Enumerable.Range(0, 50).Select(i => ($"w{i:00}", (long)(i % 5))).ToArray();

        var first = WordBudgetSelector.Select(candidates, new MaxWordsLimit(12), seed: 12345);
        var second = WordBudgetSelector.Select(candidates, new MaxWordsLimit(12), seed: 12345);
        var different = WordBudgetSelector.Select(candidates, new MaxWordsLimit(12), seed: 99999);

        Assert.Equal(first.Selected, second.Selected);
        Assert.Equal(first.NotParsed, second.NotParsed);
        Assert.NotEqual(first.Selected, different.Selected);
    }

    [Fact]
    public void QueryWordsWithMaxWordsMarksUnparsedAsNotParsedAndParsesSameWordsOnBothSides()
    {
        var corpusPath = Path.Combine(_folder, "words.tsv");
        File.WriteAllLines(corpusPath, Enumerable.Range(1, 12).Select(i => $"word{i:00}\t{i * 10}"));
        var grammarAt = Path.Combine(_folder, "at.fwdata");
        var grammarVs = Path.Combine(_folder, "vs.fwdata");
        File.WriteAllText(grammarAt, "at-grammar");
        File.WriteAllText(grammarVs, "vs-grammar");
        var cacheRoot = Path.Combine(_folder, "cache");
        var builder = new RecordingBuilder();

        var request = new CorpusFormsRequest(corpusPath, GrammarPath: grammarAt, BaselineGrammarPath: grammarVs, Limit: 50)
        {
            ReadParse = true,
            MaxWords = "4",
            MaxWordsSeed = 11,
        };

        var outcome = CorpusQueryCommand.Forms(request, Actor.Person("test"), null, CancellationToken.None, indexBuilder: builder, cacheRoot: cacheRoot);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var response = outcome.Value!;

        // Both sides parsed the exact same 4 words.
        Assert.Equal(2, builder.Batches.Count);
        Assert.Equal(builder.Batches[0].Order(StringComparer.Ordinal), builder.Batches[1].Order(StringComparer.Ordinal));
        Assert.Equal(4, builder.Batches[0].Count);

        // 4 parsed, 8 not-parsed (never failed / same / gained / lost / unknown).
        Assert.NotNull(response.ReadingsInfo);
        Assert.False(response.ReadingsInfo!.Complete);
        Assert.Equal(8, response.ReadingsInfo.NotParsed);
        Assert.Equal(0, response.ReadingsInfo.Failed);
        Assert.NotNull(response.MaxWords);
        Assert.True(response.MaxWords!.Limited);
        Assert.Equal(4, response.MaxWords.Parsed);
        Assert.Equal(8, response.MaxWords.NotParsed);
        Assert.Equal(11, response.MaxWords.Seed);

        var notParsedRows = response.Rows.Where(r => r.ParseState == ReadingStates.NotParsed).ToList();
        Assert.Equal(8, notParsedRows.Count);
        Assert.All(notParsedRows, row =>
        {
            Assert.Null(row.Readings);
            Assert.NotNull(row.Vs);
            Assert.Equal(ReadingStates.NotParsed, row.Vs!.ParseState);
            Assert.Equal(BaselineSet.NotParsed, row.Vs.ChangeKind);
        });
    }

    [Fact]
    public void QueryWordsCliFlagOverridesProjectConfigMaxWords()
    {
        var projectPath = Path.Combine(_folder, "Project.fwdata");
        File.WriteAllText(projectPath, "grammar-content");
        File.WriteAllText(Path.Combine(_folder, "Project.motif.toml"), "[parser]\nmax-words = 2\n");
        var corpusPath = Path.Combine(_folder, "words.tsv");
        File.WriteAllLines(corpusPath, Enumerable.Range(1, 6).Select(i => $"word{i:00}\t{i * 10}"));

        var cacheRoot = Path.Combine(_folder, "cache-cfg");
        var fromConfig = CorpusQueryCommand.Forms(
            new CorpusFormsRequest(corpusPath, Where: "form exists", GrammarPath: projectPath, ProjectPath: projectPath, Limit: 50) { ReadParse = true },
            Actor.Person("test"), null, CancellationToken.None, indexBuilder: new RecordingBuilder(), cacheRoot: cacheRoot);
        Assert.True(fromConfig.Succeeded, fromConfig.Refusal?.Message);
        Assert.Equal(2, fromConfig.Value!.MaxWords!.Parsed);
        Assert.Equal(4, fromConfig.Value.MaxWords.NotParsed);

        var cacheRootOverride = Path.Combine(_folder, "cache-override");
        var overridden = CorpusQueryCommand.Forms(
            new CorpusFormsRequest(corpusPath, Where: "form exists", GrammarPath: projectPath, ProjectPath: projectPath, Limit: 50) { ReadParse = true, MaxWords = "all" },
            Actor.Person("test"), null, CancellationToken.None, indexBuilder: new RecordingBuilder(), cacheRoot: cacheRootOverride);
        Assert.True(overridden.Succeeded, overridden.Refusal?.Message);
        Assert.Equal(6, overridden.Value!.MaxWords!.Parsed);
        Assert.Equal(0, overridden.Value.MaxWords.NotParsed);
        Assert.True(overridden.Value.ReadingsInfo!.Complete);
    }

    [Fact]
    public void QueryWordsWhereFormInTreatsNamedWordsAsExplicit()
    {
        var corpusPath = Path.Combine(_folder, "words.tsv");
        File.WriteAllLines(corpusPath, Enumerable.Range(1, 10).Select(i => $"item{i:00}\t{100 - i}"));
        var grammarPath = Path.Combine(_folder, "g.fwdata");
        File.WriteAllText(grammarPath, "grammar");
        var builder = new RecordingBuilder();

        var outcome = CorpusQueryCommand.Forms(
            new CorpusFormsRequest(corpusPath, Where: "form in item07,item08,item09,item10", GrammarPath: grammarPath, Limit: 50)
            {
                ReadParse = true,
                MaxWords = "2",
            },
            Actor.Person("test"), null, CancellationToken.None, indexBuilder: builder, cacheRoot: Path.Combine(_folder, "cache"));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var parsed = Assert.Single(builder.Batches);
        Assert.Equal(4, parsed.Count);
        Assert.Contains("item07", parsed);
        Assert.Contains("item08", parsed);
        Assert.Contains("item09", parsed);
        Assert.Contains("item10", parsed);
        Assert.All(outcome.Value!.Rows, row => Assert.Equal(ReadingStates.Parsed, row.ParseState));
    }

    [Fact]
    public void QueryWordsExportRefusesWhenLimitedByMaxWords()
    {
        var corpusPath = Path.Combine(_folder, "export-words.tsv");
        File.WriteAllLines(corpusPath, Enumerable.Range(1, 6).Select(i => $"w{i:00}\t{i * 10}"));
        var grammarPath = Path.Combine(_folder, "export-g.fwdata");
        File.WriteAllText(grammarPath, "grammar");

        var outcome = CorpusQueryCommand.Forms(
            new CorpusFormsRequest(corpusPath, Where: "form exists", GrammarPath: grammarPath, Limit: 50)
            {
                WithExport = true,
                MaxWords = "2",
            },
            Actor.Person("test"), null, CancellationToken.None, indexBuilder: new RecordingBuilder(), cacheRoot: Path.Combine(_folder, "cache-exp"));

        Assert.False(outcome.Succeeded);
        Assert.Contains("not parsed", outcome.Refusal!.Message, StringComparison.Ordinal);
        Assert.Contains("--max-words all", outcome.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ExportReadingsReportCountsNotParsedAndMarksIncomplete()
    {
        var export = new WordsExportFile.Content(
            new ExportHeader(WordsExportFormat.Marker, WordsExportFormat.Version, "test-build", "sha256:" + new string('a', 64), "baseline", "corpus", null, null, 2, null),
            new Dictionary<string, WordsExportWord>(StringComparer.Ordinal)
            {
                ["parsed1"] = new("parsed1", 10, ReadingStates.Parsed, []),
                ["unparsed1"] = new("unparsed1", 5, ReadingStates.NotParsed, []),
            });
        var readings = new ExportReadings(export, SignatureForm.Allomorphs);
        var report = readings.Report(["parsed1", "unparsed1"]);

        Assert.False(report.Complete);
        Assert.Equal(1, report.NotParsed);
        Assert.Equal(0, report.Failed);
        Assert.Contains("not parsed", report.Note, StringComparison.Ordinal);
    }

    [Fact]
    public void QueryWordsCachedFullAtDoesNotWidenVsBeyondMaxWords()
    {
        var corpusPath = Path.Combine(_folder, "cache-at-words.tsv");
        var allWords = Enumerable.Range(1, 10).Select(i => $"cw{i:00}").ToArray();
        File.WriteAllLines(corpusPath, allWords.Select((w, i) => $"{w}\t{(i + 1) * 10}"));
        var grammarAt = Path.Combine(_folder, "cache-at.fwdata");
        var grammarVs = Path.Combine(_folder, "cache-vs.fwdata");
        File.WriteAllText(grammarAt, "at-full-cached");
        File.WriteAllText(grammarVs, "vs-cold");
        var cacheRoot = Path.Combine(_folder, "cache-symmetric");

        // Warm full cache for --at only.
        var warmBuilder = new RecordingBuilder();
        var warm = CorpusQueryCommand.Forms(
            new CorpusFormsRequest(corpusPath, Where: "form exists", GrammarPath: grammarAt, Limit: 50)
            {
                ReadParse = true,
                MaxWords = "all",
            },
            Actor.Person("test"), null, CancellationToken.None, indexBuilder: warmBuilder, cacheRoot: cacheRoot);
        Assert.True(warm.Succeeded, warm.Refusal?.Message);
        Assert.Equal(10, Assert.Single(warmBuilder.Batches).Count);

        // Now compare --at (full cached) vs --vs (cold) with max-words = 3.
        var compareBuilder = new RecordingBuilder();
        var compared = CorpusQueryCommand.Forms(
            new CorpusFormsRequest(corpusPath, Where: "form exists", GrammarPath: grammarAt, BaselineGrammarPath: grammarVs, Limit: 50)
            {
                ReadParse = true,
                MaxWords = "3",
                MaxWordsSeed = 9,
            },
            Actor.Person("test"), null, CancellationToken.None, indexBuilder: compareBuilder, cacheRoot: cacheRoot);
        Assert.True(compared.Succeeded, compared.Refusal?.Message);

        // Only --vs should have built, and ONLY 3 words (NOT all 10!).
        var vsBatch = Assert.Single(compareBuilder.Batches);
        Assert.Equal(3, vsBatch.Count);
        Assert.Equal(3, compared.Value!.MaxWords!.Parsed);
        Assert.Equal(7, compared.Value.MaxWords.NotParsed);
        Assert.Equal(7, compared.Value.Rows.Count(r => r.ParseState == ReadingStates.NotParsed));
    }

    [Fact]
    public void QueryWordsNotParsedHasNullVsReadingsAndEmptySignature()
    {
        var cell = BaselineSet.Compare(new WordReadings(ReadingStates.NotParsed, []), new WordReadings(ReadingStates.NotParsed, []));
        Assert.Equal(BaselineSet.NotParsed, cell.ChangeKind);
        Assert.Empty(BaselineSet.Value(cell, "vs.readings"));
        Assert.Empty(BaselineSet.Value(cell, "vs.signature"));

        var engine = new JsonObject
        {
            ["matched"] = 1,
            ["rows"] = new JsonArray(new JsonObject
            {
                ["form"] = "w1",
                ["tokens"] = 5,
                ["parseState"] = ReadingStates.NotParsed,
                ["vs"] = new JsonObject { ["parseState"] = ReadingStates.NotParsed, ["readings"] = 0, ["changeKind"] = BaselineSet.NotParsed },
            }),
        };
        var reshaped = SIL.Motif.Contract.Query.Subjects.WordsAnswer.Reshape(engine, [], new JsonObject { ["subject"] = "words" });
        var row = reshaped["rows"]![0]!.AsObject();
        Assert.Null(row["vs"]!["readings"]);
    }

    [Fact]
    public void DeclaredReadingChangesMarksNotParsedAsUnjudgedAndNotMet()
    {
        var lossFile = Path.Combine(_folder, "loss.txt");
        File.WriteAllText(lossFile, string.Empty);
        var (declared, problem, refusal) = SIL.Motif.Commands.Review.DeclaredReadingChanges.Read(lossFile, null, null);
        Assert.Null(problem);
        Assert.Null(refusal);

        var result = declared!.Judge([("w1", 5L, BaselineSet.Same), ("w2", 3L, BaselineSet.NotParsed)]);
        Assert.Equal(1, result["unjudged"]!.GetValue<long>());
        Assert.Equal(1, result["notParsed"]!.GetValue<long>());
        Assert.False(result["met"]!.GetValue<bool>());
    }

    [Fact]
    public void QueryWordsNegatedFormIsNotTreatedAsExplicit()
    {
        var corpusPath = Path.Combine(_folder, "neg-words.tsv");
        File.WriteAllLines(corpusPath, Enumerable.Range(1, 10).Select(i => $"neg{i:00}\t{100 - i}"));
        var grammarPath = Path.Combine(_folder, "neg-g.fwdata");
        File.WriteAllText(grammarPath, "grammar");
        var builder = new RecordingBuilder();

        var outcome = CorpusQueryCommand.Forms(
            new CorpusFormsRequest(corpusPath, Where: "not (form in neg07,neg08,neg09,neg10)", GrammarPath: grammarPath, Limit: 50)
            {
                ReadParse = true,
                MaxWords = "2",
            },
            Actor.Person("test"), null, CancellationToken.None, indexBuilder: builder, cacheRoot: Path.Combine(_folder, "cache-neg"));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var parsed = Assert.Single(builder.Batches);
        Assert.Equal(2, parsed.Count);
    }
}
