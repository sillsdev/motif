using System.Text.Json.Nodes;
using SIL.Motif.Commands.Queries;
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

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            Batches.Add([.. words.Order(StringComparer.Ordinal)]);
            var path = Path.Combine(Directory.CreateTempSubdirectory("recorded-shared").FullName, "analyses.jsonl");
            File.WriteAllLines(path, words.Select(word => new JsonObject
            {
                ["schema"] = "pangloss.parse-analysis", ["schemaVersion"] = 1, ["index"] = 0, ["word"] = word, ["elapsedMs"] = 0,
                ["capped"] = Stopped.GetValueOrDefault(word) == "capped", ["timedOut"] = Stopped.GetValueOrDefault(word) == "timedOut",
                ["invalidShape"] = false, ["analyses"] = new JsonArray(), ["unavailable"] = new JsonArray(),
            }.ToJsonString()));
            return path;
        }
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

        Assert.Equal(["a", "b"], held.Order(StringComparer.Ordinal));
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
}
