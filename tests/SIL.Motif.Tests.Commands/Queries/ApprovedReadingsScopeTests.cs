using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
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

    // Every word parses to nothing; "slow" times out.
    private sealed class Counting : IRealizesIndexBuilder
    {
        public List<string[]> Asked { get; } = [];

        public string Identity { get; } = "approved-scope".PadRight(16, '0');

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            Asked.Add([.. words.Order(StringComparer.Ordinal)]);
            var path = Path.Combine(Directory.CreateTempSubdirectory("recorded-scope").FullName, "analyses.jsonl");
            File.WriteAllLines(path, words.Select((word, index) => new JsonObject
            {
                ["schema"] = "pangloss.parse-analysis", ["schemaVersion"] = 1, ["index"] = index, ["word"] = word, ["elapsedMs"] = 0,
                ["capped"] = false, ["timedOut"] = word == "slow", ["invalidShape"] = false, ["analyses"] = new JsonArray(), ["unavailable"] = new JsonArray(),
            }.ToJsonString()));
            return path;
        }
    }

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
    public void AFullQueryAfterANarrowedOneParsesEveryWord()
    {
        var request = Request("alpha");
        Run(request);
        Run(request with { Approved = null, Where = "readings >= 0" });
        Assert.Equal(AllWords, _builder.Asked[^1]);
    }
}
