using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Which words an approved comparison asks the parser for: the approved words of the Source, unless the query reads others.</summary>
public sealed class ApprovedReadingsScopeTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("approved-readings-scope").FullName;
    private readonly Counting _builder = new();

    public void Dispose() => Directory.Delete(_folder, true);

    private static readonly Guid Msa = Guid.Parse("00000000-0000-0000-0000-0000000000c1");

    // Every word parses to nothing unless Morph is set, which gives "alpha" one; "slow" times out.
    private sealed class Counting : IRealizesIndexBuilder
    {
        public List<string[]> Asked { get; } = [];

        public bool Morph { get; set; }

        public string Identity { get; } = "approved-scope".PadRight(16, '0');

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            Asked.Add([.. words.Order(StringComparer.Ordinal)]);
            var path = Path.Combine(Directory.CreateTempSubdirectory("recorded-scope").FullName, "analyses.jsonl");
            File.WriteAllLines(path, words.Select((word, index) => new JsonObject
            {
                ["schema"] = "pangloss.parse-analysis", ["schemaVersion"] = 1, ["index"] = index, ["word"] = word, ["elapsedMs"] = 0,
                ["capped"] = false, ["timedOut"] = word == "slow", ["invalidShape"] = false, ["analyses"] = Morph && word == "alpha" ? OneMorph() : new JsonArray(), ["unavailable"] = new JsonArray(),
            }.ToJsonString()));
            return path;
        }
    }

    private static JsonArray OneMorph() => new(new JsonObject
    {
        ["morphs"] = new JsonArray(new JsonObject { ["form"] = "x", ["msa"] = Msa.ToString("D"), ["inflType"] = null, ["guessedString"] = null }),
        ["morphSpans"] = new JsonObject { ["morphemes"] = new JsonArray(), ["segmentCount"] = 1, ["surface"] = "alpha", ["unattributed"] = new JsonArray() },
    });

    private const string Source = "Alpha\t9\nslow\t7\nother\t5\nmore\t3\nlast\t1\n";
    private static readonly string[] AllWords = ["alpha", "last", "more", "other", "slow"];

    private CorpusFormsRequest Request(params string[] approved)
    {
        var corpus = Path.Combine(_folder, "words.tsv");
        File.WriteAllText(corpus, Source);
        var grammar = Path.Combine(_folder, "grammar.json");
        File.WriteAllText(grammar, "grammar");
        var file = Path.Combine(_folder, "approved.jsonl");
        File.WriteAllLines(file, approved.Select(word => "{\"type\": \"" + word + "\", \"readings\": [{\"gloss\": \"g\", \"class\": \"correct\"}]}"));
        return new CorpusFormsRequest(corpus, GrammarPath: grammar, ProjectPath: "p.fwdata", Approved: file, FoldCase: true);
    }

    private static MorphCatalog Catalog() => MorphCatalog.From(Array.Empty<(string, string, string, string?)>());

    private CorpusFormsResponse Run(CorpusFormsRequest request, string cache = "cache")
    {
        var outcome = CorpusQueryCommand.Forms(request, TestActors.Person, null, default, _builder, Path.Combine(_folder, cache), catalog: Catalog());
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!;
    }

    [Fact]
    public void OnlyTheApprovedWordsOfTheSourceAreParsedAndTheReportEqualsAFullParse()
    {
        var request = Request("alpha", "slow", "gone");
        var narrowed = Run(request);
        Assert.Equal(["alpha", "slow"], Assert.Single(_builder.Asked));

        var full = Run(request with { Where = "readings >= 0" }, "full-cache");
        Assert.Equal(AllWords, _builder.Asked[^1]);
        Assert.Equal(JsonSerializer.Serialize(full.Approved), JsonSerializer.Serialize(narrowed.Approved));
        Assert.Equal((2, 1, false), (narrowed.ReadingsInfo!.Types, narrowed.ReadingsInfo.TimedOut, narrowed.ReadingsInfo.Complete));
        Assert.Equal(("absent", 0L), Assert.Single(narrowed.Approved!.Words, word => !word.InCorpus) is var gone ? (gone.ParseState, gone.Tokens) : default);
    }

    [Fact]
    public void CompleteSpeaksOfTheComparedWordsAndUnparsedRowsClaimNoState()
    {
        var response = Run(Request("alpha") with { Limit = 10 });
        Assert.True(response.Approved!.Complete);
        Assert.Equal(1, response.ReadingsInfo!.Types);
        Assert.Equal(5, response.Rows.Count);
        Assert.All(response.Rows, row => { Assert.Null(row.Readings); Assert.NotEqual("absent", row.ParseState); });
    }

    [Fact]
    public void ASourceHoldingNoApprovedWordParsesNothing()
    {
        var response = Run(Request("gone"));
        Assert.Empty(_builder.Asked);
        Assert.Equal("absent", Assert.Single(response.Approved!.Words).ParseState);
    }

    [Theory]
    [InlineData("readings >= 0", null)]
    [InlineData("parse.state = none", null)]
    [InlineData("signature = x", null)]
    [InlineData(null, "readings")]
    [InlineData(null, "parse.state")]
    [InlineData(null, "signature")]
    public void AQueryThatReadsOtherWordsStillParsesThem(string? where, string? groupBy)
    {
        Run(Request("alpha") with { Where = where, GroupBy = groupBy });
        Assert.Equal(AllWords, Assert.Single(_builder.Asked));
    }

    [Fact]
    public void RowsWrittenToAFileStillParseEveryWord()
    {
        Run(Request("alpha") with { Out = Path.Combine(_folder, "rows.jsonl") });
        Assert.Equal(AllWords, Assert.Single(_builder.Asked));
    }

    [Fact]
    public void ACallerThatSharesTheParseGetsEveryWordParsed()
    {
        Run(Request("alpha") with { ParseAllWords = true });
        Assert.Equal(AllWords, Assert.Single(_builder.Asked));
    }

    // realizes parses the whole Source itself, so the comparison reads that index and adds none of its own.
    [Fact]
    public void ARealizesQueryParsesTheSourceOnce()
    {
        _builder.Morph = true;
        Run(Request("alpha") with { ProjectPath = null, Where = "realizes(msa:" + CanonicalId.FromGuid(Msa).Value + ", attested)" });
        Assert.Equal(AllWords, Assert.Single(_builder.Asked));
    }

    [Fact]
    public void AStoredIndexOfTheWholeSourceIsReadInsteadOfParsing()
    {
        var request = Request("alpha", "gone");
        Run(request with { Approved = null, Where = "readings >= 0" });
        var response = Run(request);
        Assert.Single(_builder.Asked);
        Assert.Equal(1, response.ReadingsInfo!.Types);
    }

    [Fact]
    public void AStoredIndexWhereAnApprovedWordTimedOutIsNotRead()
    {
        var request = Request("slow");
        Run(request with { Approved = null, Where = "readings >= 0" });
        Run(request);
        Assert.Equal(["slow"], _builder.Asked[^1]);
    }

    [Theory]
    [InlineData("alpha")]
    [InlineData("gone")]
    public void AMissingGrammarIsReportedWhetherOrNotAnApprovedWordIsInTheSource(string approved)
    {
        var request = Request(approved) with { GrammarPath = Path.Combine(_folder, "no-such-grammar.json") };
        Assert.ThrowsAny<IOException>(() => Run(request));
    }

    [Fact]
    public void TheResponseSaysTheParseCoversTheComparedWordsOnly()
    {
        Assert.Contains("only the approved words that occur in the source", Run(Request("alpha")).ReadingsInfo!.Note);
    }

    [Fact]
    public void AFullQueryAfterANarrowedOneParsesTheRest()
    {
        var request = Request("alpha");
        Run(request);
        Run(request with { Approved = null, Where = "readings >= 0" });
        Assert.Equal(AllWords.Where(word => word != "alpha"), _builder.Asked[^1]);
    }
}
