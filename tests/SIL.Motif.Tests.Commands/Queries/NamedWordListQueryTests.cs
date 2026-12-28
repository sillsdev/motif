using System.Text.Json.Nodes;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>A word list the caller names is parsed completely, and an answer that <c>max-words</c> cut says so and holds no total.</summary>
[Trait("MotifTestLevel", "Unit")]
public sealed class NamedWordListQueryTests : IDisposable
{
    private readonly TestTempDirectory _temp = TestTempDirectory.Create("named-word-list");

    public void Dispose() => _temp.Dispose();

    private sealed class Builder : IRealizesIndexBuilder
    {
        public string Identity { get; } = "named-list-test".PadRight(16, '0');

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            var path = Path.Combine(Directory.CreateTempSubdirectory("recorded-named").FullName, "analyses.jsonl");
            File.WriteAllLines(path, words.Select(word => new JsonObject
            {
                ["schema"] = "pangloss.parse-analysis", ["schemaVersion"] = 1, ["index"] = 0, ["word"] = word, ["elapsedMs"] = 0,
                ["capped"] = false, ["timedOut"] = false, ["invalidShape"] = false, ["analyses"] = new JsonArray(), ["unavailable"] = new JsonArray(),
            }.ToJsonString()));
            return path;
        }
    }

    private string Words(int count)
    {
        var path = Path.Combine(_temp.FullName, $"words-{count}.tsv");
        File.WriteAllLines(path, Enumerable.Range(1, count).Select(i => $"word{i:0000}\t1"));
        return path;
    }

    private string Project(int? maxWords = null)
    {
        var path = Path.Combine(_temp.FullName, "p.fwdata");
        File.WriteAllText(path, "grammar");
        if (maxWords is { } limit) File.WriteAllText(Path.Combine(_temp.FullName, "p.motif.toml"), $"[parser]\nmax-words = {limit}\n");
        return path;
    }

    private Func<CorpusFormsRequest, CommandOutcome<CorpusFormsResponse>> Engine(string project) => forms =>
        CorpusQueryCommand.Forms(forms with { At = null, GrammarPath = project, ProjectPath = project }, TestActors.Person, null, default,
            new Builder(), Path.Combine(_temp.FullName, "cache"));

    private JsonObject Read(string source, int? projectMaxWords = null, string? maxWords = null, int? limit = null, string? cursor = null,
        string? group = null, SubjectOut? output = null)
    {
        var project = Project(projectMaxWords);
        var request = new SubjectQueryRequest(null, "words", "file:" + project, Select: group is null ? "form,parse.state" : null, Group: group,
            Limit: limit, Cursor: cursor, In: source, MaxWords: maxWords);
        var outcome = WordsSubject.Run(request, output, TestActors.Person, default, Engine(project));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);
        return outcome.Value!;
    }

    private const string FourOfTwelve = "4 of 12 words parsed; no totals. For all: --max-words all";

    private static void AssertCut(JsonObject answer)
    {
        Assert.Equal("partial", answer.First().Key);
        Assert.Equal(FourOfTwelve, answer["partial"]!.GetValue<string>());
        Assert.False(answer.ContainsKey("total"));
        Assert.False(answer.ContainsKey("totals"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(4)]
    public void AFileOf1500WordsIsAnsweredCompletely(int? projectMaxWords)
    {
        var answer = Read("file:" + Words(1500), projectMaxWords);

        Assert.False(answer.ContainsKey("partial"));
        Assert.Equal(1500, answer["total"]!.GetValue<int>());
        Assert.Equal(1500, answer["maxWords"]!["parsed"]!.GetValue<int>());
        Assert.Equal(0, answer["maxWords"]!["notParsed"]!.GetValue<int>());
    }

    [Fact]
    public void TheCallsOwnMaxWordsCutsANamedListAndTheAnswerSaysSoFirstWithoutTotals()
    {
        var answer = Read("file:" + Words(12), maxWords: "4");

        AssertCut(answer);
        Assert.Equal(12, answer["rows"]!.AsArray().Count);
    }

    [Fact]
    public void TheProjectsMaxWordsStillCutsASourceTheCallerDidNotNameAsAFile()
    {
        AssertCut(Read("corpus:" + Words(12), projectMaxWords: 4));
    }

    [Fact]
    public void ACutGroupedAnswerHasNoTotals()
    {
        var answer = Read("file:" + Words(12), maxWords: "4", group: "parse.state");

        AssertCut(answer);
        Assert.Equal(12, answer["groups"]!.AsArray().Sum(group => group!["types"]!.GetValue<int>()));
    }

    [Fact]
    public void ACutAnswerWrittenToAFileHasNoTotals()
    {
        var answer = Read("file:" + Words(12), maxWords: "4", output: new SubjectOut(Path.Combine(_temp.FullName, "rows.tsv"), "tsv", true));

        AssertCut(answer);
        Assert.Equal(12, answer["out"]!["rows"]!.GetValue<int>());
    }

    [Fact]
    public void ACutAnswerPagesToTheLastRowAndEveryPageSaysItIsPartial()
    {
        var source = "file:" + Words(12);
        var forms = new List<string>();
        var parsed = 0;
        string? cursor = null;
        do
        {
            var page = Read(source, maxWords: "4", limit: 5, cursor: cursor);
            AssertCut(page);
            forms.AddRange(page["rows"]!.AsArray().Select(row => row!["form"]!.GetValue<string>()));
            parsed += page["rows"]!.AsArray().Count(row => row!["parseState"]!.GetValue<string>() != "not-parsed");
            cursor = page["nextCursor"]?.GetValue<string>();
        }
        while (cursor is not null);

        Assert.Equal(12, forms.Distinct().Count());
        Assert.Equal(12, forms.Count);
        Assert.Equal(4, parsed);
    }

    private AllomorphAttestation Attest(string source, int? projectMaxWords = null, string? maxWords = null)
    {
        var project = Project(projectMaxWords);
        var catalog = MorphCatalog.From(Array.Empty<(string, string, string, string?)>());
        var outcome = AllomorphAttestation.Collect(project, "file:" + project, source, ReadSubjects.Entries, TestActors.Person, default,
            forms => CorpusQueryCommand.Forms(forms with { At = null, GrammarPath = project }, TestActors.Person, null, default,
                new Builder(), Path.Combine(_temp.FullName, "cache"), catalog: catalog), maxWords);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);
        return outcome.Value!;
    }

    [Fact]
    public void EntriesOverANamedFileParseEveryWordWhateverTheProjectSets()
    {
        var attested = Attest("file:" + Words(12), projectMaxWords: 4);

        Assert.Null(attested.Partial);
        Assert.Equal(12, attested.Header["parsed"]!.GetValue<int>());
    }

    [Fact]
    public void EntriesNeverCountAWordThatWasNotParsedAsParsed()
    {
        var attested = Attest("file:" + Words(12), maxWords: "4");

        Assert.Equal(4, attested.Header["parsed"]!.GetValue<int>());
        Assert.Equal("4 of 12 words parsed; no attested counts. For all: --max-words all", attested.Partial);
    }
}
