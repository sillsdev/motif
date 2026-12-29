using System.Text.Json.Nodes;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>A word an earlier query parsed under the same grammar, parser and casing is not parsed again, whatever list it was in.</summary>
[Trait("MotifTestLevel", "Unit")]
public sealed class SharedWordParseTests : IDisposable
{
    private readonly TestTempDirectory _temp = TestTempDirectory.Create("shared-word-parse");

    public void Dispose() => _temp.Dispose();

    private sealed class Builder(string identity = "shared-words-build") : IRealizesIndexBuilder
    {
        public string Identity { get; } = identity.PadRight(16, '0');

        public List<string[]> Batches { get; } = [];

        /// <summary>Words answered as stopped, by the flag the parser would set.</summary>
        public Dictionary<string, string> Stopped { get; } = [];

        /// <summary>Gives every word one reading of one morph.</summary>
        public bool Reads { get; init; }

        /// <summary>How often the reading's morph occurs; null for a parse that does not say.</summary>
        public int? Times { get; init; }

        public string? Guess { get; init; }

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            Batches.Add([.. words.Order(StringComparer.Ordinal)]);
            var path = Path.Combine(Directory.CreateTempSubdirectory("recorded-shared").FullName, "analyses.jsonl");
            File.WriteAllLines(path, words.Select(word => new JsonObject
            {
                ["schema"] = "pangloss.parse-analysis", ["schemaVersion"] = 1, ["index"] = 0, ["word"] = word, ["elapsedMs"] = 0,
                ["capped"] = Stopped.GetValueOrDefault(word) == "capped", ["timedOut"] = Stopped.GetValueOrDefault(word) == "timedOut",
                ["invalidShape"] = false, ["analyses"] = Analyses(), ["unavailable"] = new JsonArray(),
            }.ToJsonString()));
            return path;
        }

        private JsonArray Analyses()
        {
            if (!Reads) return [];
            var reading = new JsonObject { ["morphs"] = new JsonArray(Morph()) };
            if (Times is { } times) reading["morphOccurrences"] = new JsonArray([.. Enumerable.Range(0, times).Select(_ => Morph())]);
            return new JsonArray(reading);
        }

        private JsonNode Morph() => new JsonObject
        {
            ["form"] = "11111111-1111-1111-1111-111111111111", ["msa"] = "22222222-2222-2222-2222-222222222222",
            ["inflType"] = null, ["guessedString"] = Guess,
        };
    }

    private string Root => Path.Combine(_temp.FullName, "cache");

    private string Grammar(string content = "grammar")
    {
        var path = Path.Combine(_temp.FullName, content + ".fwdata");
        File.WriteAllText(path, content);
        return path;
    }

    private ParseIndexAt Parse(Builder builder, string[] words, string grammar = "grammar", string? writingSystem = null) =>
        RealizesParseIndexCache.GetOrBuild(Root, Grammar(grammar), words, builder, _ => { }, default, vernacularWritingSystem: writingSystem);

    private string[] Stored() => Directory.GetFiles(Root, "*.gz");

    [Fact]
    public void ASubsetOfAnEarlierListStartsNoParserAndWritesNothing()
    {
        var builder = new Builder();
        Parse(builder, ["a", "b", "c"]);

        var answer = Parse(builder, ["a", "b"]);

        Assert.Single(builder.Batches);
        Assert.False(answer.Built);
        Assert.Equal(2, answer.Borrowed);
        Assert.Equal(["a", "b"], answer.Index.Words.Keys.Order(StringComparer.Ordinal));
        Assert.Single(Stored());
    }

    [Fact]
    public void ALentWordKeepsItsReadings()
    {
        var builder = new Builder { Reads = true };
        var first = Parse(builder, ["a", "b"]).Index.Get("a")!;

        var lent = Parse(builder, ["a", "c"]).Index.Get("a")!;

        Assert.NotEmpty(first.Analyses);
        Assert.Equal(first.Analyses.Count, lent.Analyses.Count);
        Assert.Equal(first.Analyses[0].Morphs[0].Form, lent.Analyses[0].Morphs[0].Form);
    }

    private static JsonObject Shown(ParseIndexAt answer, string word) =>
        ParseJson.Of(RowParse.Of(word, new ParsedReadings(answer.Index, null).Get(word)!), ["en"])["readings"]![0]!.AsObject();

    [Fact]
    public void ALentWordShowsItsRepeatsAndGuessAsAFreshlyParsedOne()
    {
        var builder = new Builder { Reads = true, Times = 3, Guess = "tad" };
        Parse(builder, ["a", "b"]);

        var answer = Parse(builder, ["a", "c"]);

        Assert.Equal(1, answer.Borrowed);
        Assert.Equal(Shown(answer, "c").ToJsonString(), Shown(answer, "a").ToJsonString());
        Assert.Equal(3, Shown(answer, "a")["occurrences"]![0]!.AsArray().Count);
        Assert.Equal("tad", (string?)Shown(answer, "a")["morphs"]![0]!["guessed"]);
    }

    [Fact]
    public void AWordLentWithoutRecordedRepeatsIsNotShownAsHavingNone()
    {
        Parse(new Builder { Reads = true }, ["a"]);

        var answer = Parse(new Builder { Reads = true, Times = 1 }, ["a", "c"]);

        Assert.Null(new ParsedReadings(answer.Index, null).Get("a")!.Readings[0].Occurrences);
        Assert.NotNull(new ParsedReadings(answer.Index, null).Get("c")!.Readings[0].Occurrences);
    }

    [Fact]
    public void AQueryThatNamesNoWordSaysNothingOfUnrecordedRepeats()
    {
        Query(new Builder { Reads = true }, 1, 10);

        var answer = Query(new Builder { Reads = true, Times = 1 }, 2, 10);

        Assert.DoesNotContain("repeated ending", answer.ReadingsInfo?.Note ?? "");
    }

    [Fact]
    public void AQueryOfANamedWordSaysItsStoredParseDidNotRecordRepeats()
    {
        Query(new Builder { Reads = true }, 1, 10);

        var answer = Answer(new Builder { Reads = true, Times = 1 }, Paged(2, "form = word0001") with { ReadParse = true });

        Assert.Contains("1 word comes from a parse that did not record repeated endings", answer.ReadingsInfo!.Note);
    }

    [Fact]
    public void AComparisonThatCannotTellARepeatSaysSoForTheWordsItReadsAsSame()
    {
        Parse(new Builder { Reads = true }, ["word0001"], "before");

        var answer = Query(new Builder { Reads = true, Times = 1 }, 1, 10, against: Grammar("before"));

        Assert.Contains("1 word shows no changed reading, but one side's parse did not record repeated endings",
            answer.ReadingsInfo!.Note);
    }

    [Fact]
    public void ASelectedMorphSequenceShowsARepeatedEnding()
    {
        var answer = Parse(new Builder { Reads = true, Times = 2 }, ["word0001"]);
        var corpus = CorpusWordList.ParseTsv("word0001\t1\n");

        var rows = CorpusFormsQuery.Run(corpus, null, null, new ParsedReadings(answer.Index, null), withMorphSeq: true);

        Assert.Equal(["22222222 + 22222222"], Assert.Single(rows).MorphSeq!);
    }

    [Fact]
    public void AnIndexThatCannotBeStoredStillAnswersAndSaysSo()
    {
        var builder = new Builder();
        var grammar = Grammar();
        var digest = ((IRealizesIndexBuilder)builder).PeekDigest(grammar, Root)!;
        // A folder in the place of the file makes storing fail on every platform.
        Directory.CreateDirectory(Path.Combine(Root, RealizesParseIndexCache.KeyFor(digest, ["a"], builder.Identity)));
        var told = new List<string>();

        var answer = RealizesParseIndexCache.GetOrBuild(Root, grammar, ["a"], builder, told.Add, default);

        Assert.NotNull(answer.Index.Get("a"));
        Assert.Contains(told, line => line.Contains("was not stored", StringComparison.Ordinal));
    }

    [Fact]
    public void AListAnsweredByItsOwnStoredParseCountsNoWordAsTakenFromAnother()
    {
        var builder = new Builder();

        Assert.Equal(0, Parse(builder, ["a", "b"]).Borrowed);
        Assert.Equal(0, Parse(builder, ["a", "b"]).Borrowed);
    }

    [Fact]
    public void AnOverlappingListParsesOnlyTheRest()
    {
        var builder = new Builder();
        Parse(builder, ["a", "b"]);
        Parse(builder, ["c"]);

        var answer = Parse(builder, ["a", "c", "d"]);

        Assert.Equal(["d"], builder.Batches[^1]);
        Assert.Equal(2, answer.Borrowed);
        Assert.Equal(3, answer.Index.Words.Count);
    }

    [Theory]
    [InlineData("other-grammar", "shared-words-build", null)]
    [InlineData("grammar", "another-parser-build", null)]
    [InlineData("grammar", "shared-words-build", "tr")]
    public void AnotherGrammarParserOrCasingSharesNothing(string grammar, string identity, string? writingSystem)
    {
        Parse(new Builder(), ["a", "b"]);
        var other = new Builder(identity);

        var answer = Parse(other, ["a"], grammar, writingSystem);

        Assert.Equal(["a"], Assert.Single(other.Batches));
        Assert.Equal(0, answer.Borrowed);
    }

    [Fact]
    public void AWordTheWorkLimitStoppedIsLentAsCappedAndATimedOutOneIsParsedAgain()
    {
        var builder = new Builder { Stopped = { ["b"] = "capped", ["c"] = "timedOut" } };
        Parse(builder, ["a", "b", "c"]);

        var answer = Parse(builder, ["b", "c"]);

        Assert.Equal(["c"], builder.Batches[^1]);
        Assert.Equal(IndexedStatus.Capped, answer.Index.Get("b")!.Status);
    }

    [Theory]
    [InlineData(nameof(IndexedStatus.MemoryCapped))]
    [InlineData(nameof(IndexedStatus.CappedAndTimedOut))]
    [InlineData(nameof(IndexedStatus.Failed))]
    public void AWordStoppedByMemoryOrTimeOrLeftUnansweredIsNeverLent(string stoppedBy)
    {
        var builder = new Builder();
        var status = Enum.Parse<IndexedStatus>(stoppedBy);
        var grammar = Grammar();
        Directory.CreateDirectory(Root);
        var words = new[] { "a", "b" };
        var digest = ((IRealizesIndexBuilder)builder).PeekDigest(grammar, Root)!;
        using (var file = File.Create(Path.Combine(Root, RealizesParseIndexCache.KeyFor(digest, words, builder.Identity))))
            new RealizesParseIndex(new Dictionary<string, IndexedWord> { ["a"] = new(status, []), ["b"] = new(IndexedStatus.Ok, []) }).Write(file);

        Parse(builder, ["a"]);

        Assert.Equal(["a"], Assert.Single(builder.Batches));
    }

    [Fact]
    public void ADamagedOrCutOffFileIsSkippedAndItsWordsAreParsed()
    {
        var builder = new Builder();
        Parse(builder, ["a", "b"]);
        var cut = Assert.Single(Stored());
        var bytes = File.ReadAllBytes(cut);
        File.WriteAllBytes(cut, bytes[..(bytes.Length / 2)]);
        Parse(builder, ["c"]);
        var damaged = Stored().Single(path => path != cut);
        File.WriteAllText(damaged, "not gzip");

        var answer = Parse(builder, ["a", "c"]);

        Assert.Equal(["a", "c"], builder.Batches[^1]);
        Assert.Equal(0, answer.Borrowed);
    }

    [Fact]
    public void WordsAreStoredWhicheverListHeldThem()
    {
        var builder = new Builder { Stopped = { ["c"] = "timedOut" } };
        Parse(builder, ["a"]);
        Parse(builder, ["b", "c"]);

        var held = RealizesParseIndexCache.StoredWords(Root, Grammar(), ["a", "b", "c", "d"], builder, default);

        Assert.Equal(["a", "b"], held!.Words.Keys.Order(StringComparer.Ordinal));
    }

    private CorpusFormsResponse Query(Builder builder, int count, int maxWords, string? against = null)
    {
        var list = Path.Combine(_temp.FullName, "words.tsv");
        File.WriteAllLines(list, Enumerable.Range(1, count).Select(i => $"word{i:0000}\t1"));
        var grammar = Grammar();
        var request = new CorpusFormsRequest(list, Limit: int.MaxValue, GrammarPath: grammar, Sum: "tokens")
        {
            ReadParse = true, MaxWords = maxWords.ToString(System.Globalization.CultureInfo.InvariantCulture), BaselineGrammarPath = against,
        };
        var outcome = CorpusQueryCommand.Forms(request, TestActors.Person, null, default, builder, Root,
            wordforms: _ => WordformInventory.From("en", []));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);
        return outcome.Value!;
    }

    [Fact]
    public void StoredWordsCostNothingTowardsTheLimit()
    {
        var builder = new Builder();
        Query(builder, 50, 50);

        var answer = Query(builder, 58, 10);

        Assert.Equal(8, builder.Batches[^1].Length);
        Assert.False(answer.MaxWords!.Limited);
        Assert.Equal(58, answer.MaxWords.Parsed);
        Assert.Equal(50, answer.MaxWords.Reused);
    }

    [Fact]
    public void WhatVsComparesIsChosenAsIfNothingWereStored()
    {
        var builder = new Builder();
        Query(builder, 50, 50);

        var answer = Query(builder, 58, 10, against: Grammar("before"));

        Assert.True(answer.MaxWords!.Limited);
        Assert.Equal(10, answer.MaxWords.Parsed);
    }

    private CorpusFormsRequest Paged(int count, string where, string? against = null, string? cursor = null)
    {
        var list = Path.Combine(_temp.FullName, "words.tsv");
        File.WriteAllLines(list, Enumerable.Range(1, count).Select(i => $"word{i:0000}\t1"));
        return new CorpusFormsRequest(list, Where: where, Limit: 2, Cursor: cursor, GrammarPath: Grammar(), Sum: "tokens")
        {
            MaxWords = "10", BaselineGrammarPath = against,
        };
    }

    private CommandOutcome<CorpusFormsResponse> Ask(Builder builder, CorpusFormsRequest request) =>
        CorpusQueryCommand.Forms(request, TestActors.Person, null, default, builder, Root, wordforms: _ => WordformInventory.From("en", []));

    private CorpusFormsResponse Answer(Builder builder, CorpusFormsRequest request)
    {
        var outcome = Ask(builder, request);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);
        return outcome.Value!;
    }

    private static Builder EveryThirdTimesOut(bool reads = false)
    {
        var builder = new Builder { Reads = reads };
        for (var i = 3; i <= 60; i += 3) builder.Stopped[$"word{i:0000}"] = "timedOut";
        return builder;
    }

    [Fact]
    public void ALaterPageOfAVsTermOverACutListReadsTheSameWords()
    {
        var builder = EveryThirdTimesOut();
        var before = Grammar("before");
        var first = Ask(builder, Paged(60, "vs.parse.state = none", before));
        Assert.True(first.Succeeded, first.Refusal?.Message);
        var parsed = builder.Batches.Count;

        var later = Ask(builder, Paged(60, "vs.parse.state = none", before, first.Value!.NextCursor));

        Assert.True(later.Succeeded, later.Refusal?.Message);
        Assert.Equal(parsed, builder.Batches.Count);
    }

    [Fact]
    public void ALaterPageOfRealizesParsesNothingAndIsRefusedOnceTheWordsAreGone()
    {
        const string where = "realizes(11111111-1111-1111-1111-111111111111:22222222-2222-2222-2222-222222222222, attested)";
        var builder = EveryThirdTimesOut(reads: true);
        var first = Ask(builder, Paged(12, where));
        Assert.True(first.Succeeded, first.Refusal?.Message);
        var parsed = builder.Batches.Count;

        var later = Ask(builder, Paged(12, where, cursor: first.Value!.NextCursor));
        Directory.Delete(Root, true);
        var stale = Ask(builder, Paged(12, where, cursor: first.Value!.NextCursor));

        Assert.True(later.Succeeded, later.Refusal?.Message);
        Assert.False(stale.Succeeded);
        Assert.Equal(RefusalCodes.PagingInvalid, stale.Refusal!.Code);
        Assert.Equal(parsed, builder.Batches.Count);
    }
}
