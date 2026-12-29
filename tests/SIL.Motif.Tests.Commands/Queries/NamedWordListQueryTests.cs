using System.Text.Json.Nodes;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Readings;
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

        Assert.Equal("4 of 12 words parsed; no totals; group counts may cover parsed words only. For all: --max-words all",
            answer["partial"]!.GetValue<string>());
        Assert.False(answer.ContainsKey("total"));
        Assert.False(answer.ContainsKey("totals"));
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

    private void ForgetStoredWords() => Directory.Delete(Path.Combine(_temp.FullName, "cache"), true);

    private SubjectQueryRequest Page(string source, string cursor) =>
        new(null, "words", "file:" + Project(), Select: "form,parse.state", Limit: 5, Cursor: cursor, In: source, MaxWords: "4");

    [Fact]
    public void ALaterPageIsRefusedOnceTheStoredWordsChangedAndSoIsACursorWithoutAMark()
    {
        var source = "file:" + Words(12);
        var cursor = Read(source, maxWords: "4", limit: 5)["nextCursor"]!.GetValue<string>();

        var unmarked = WordsSubject.Run(Page(source, ResultPaging.Cursor(5)), null, TestActors.Person, default, Engine(Project()));
        ForgetStoredWords();
        var stale = WordsSubject.Run(Page(source, cursor), null, TestActors.Person, default, Engine(Project()));

        foreach (var refused in new[] { unmarked, stale })
        {
            Assert.False(refused.Succeeded);
            Assert.Equal(RefusalCodes.PagingInvalid, refused.Refusal!.Code);
            Assert.Contains("start again without --cursor", refused.Refusal.Message, StringComparison.Ordinal);
        }
        Assert.False(Directory.Exists(Path.Combine(_temp.FullName, "cache")));
    }

    private CommandOutcome<AllomorphAttestation> Entries(string source, string? cursor) =>
        AllomorphAttestation.Collect(Project(), "file:" + Project(), source, ReadSubjects.Entries, TestActors.Person, default,
            forms => CorpusQueryCommand.Forms(forms with { At = null, GrammarPath = Project() }, TestActors.Person, null, default,
                new Builder(), Path.Combine(_temp.FullName, "cache"), catalog: MorphCatalog.From(Array.Empty<(string, string, string, string?)>())),
            "4", cursor);

    [Fact]
    public void ALaterPageOfEntriesCountsTheSameParseOrIsRefused()
    {
        var source = "file:" + Words(12);
        var first = Entries(source, null).Value!;
        var cursor = ResultPaging.StampedCursor(5, first.PageMark!);

        var later = Entries(source, cursor).Value!;
        Assert.Equal(first.Header.ToJsonString(), later.Header.ToJsonString());
        Assert.Equal(first.PageMark, later.PageMark);

        ForgetStoredWords();
        var stale = Entries(source, cursor);
        Assert.False(stale.Succeeded);
        Assert.Equal(RefusalCodes.PagingInvalid, stale.Refusal!.Code);
    }

    private AllomorphAttestation Attest(string source, int? projectMaxWords = null, string? maxWords = null, string? failed = null)
    {
        var project = Project(projectMaxWords);
        var catalog = MorphCatalog.From(Array.Empty<(string, string, string, string?)>());
        var outcome = AllomorphAttestation.Collect(project, "file:" + project, source, ReadSubjects.Entries, TestActors.Person, default,
            forms =>
            {
                var read = CorpusQueryCommand.Forms(forms with { At = null, GrammarPath = project }, TestActors.Person, null, default,
                    new Builder(), Path.Combine(_temp.FullName, "cache"), catalog: catalog);
                if (failed is null) return read;
                var rows = read.Value!.Rows.Select(row => row.Form == failed ? row with { Parse = row.Parse! with { State = ReadingStates.Failed } } : row);
                return CommandOutcome<CorpusFormsResponse>.Success(read.Value! with { Rows = [.. rows] });
            }, maxWords);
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
    public void EntriesDoNotCountAWordThatFailedAsParsed()
    {
        Assert.Equal(11, Attest("file:" + Words(12), failed: "word0002").Header["parsed"]!.GetValue<int>());
    }

    [Fact]
    public void EntriesRefuseMaxWordsWithoutASourceAndSayWhatToAdd()
    {
        var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest(null, "entries", "file:" + Project(), MaxWords: "4"), TestActors.Person);

        Assert.False(outcome.Succeeded);
        Assert.Contains("add --in file:<words>", outcome.Refusal!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheExpectationsOfAPartlyParsedReadSayTheirCountsCoverParsedWordsOnly()
    {
        var losses = Path.Combine(_temp.FullName, "losses.txt");
        File.WriteAllText(losses, "word0001\n");
        var declared = DeclaredReadingChanges.Read(losses, null, null).Declared!;

        var block = declared.Judge([("word0002", 1, BaselineSet.NotParsed)]);

        Assert.False(block["met"]!.GetValue<bool>());
        Assert.Equal("counts cover parsed words only", block["partial"]!.GetValue<string>());
    }

    private static JsonObject CutReshape(string key, object report)
    {
        var engine = new JsonObject
        {
            ["matched"] = 12,
            ["maxWords"] = new JsonObject { ["limited"] = true, ["parsed"] = 4, ["total"] = 12 },
            [key] = ProjectionJson.ToNode(report),
        };
        var answer = WordsAnswer.Reshape(engine, [], new JsonObject { ["subject"] = "words" });
        Assert.Equal(FourOfTwelve, answer["partial"]!.GetValue<string>());
        return answer[key]!.AsObject();
    }

    [Fact]
    public void ACutRetireEstimateHoldsNoCounts()
    {
        var some = new TypesTokens(2, 7);
        var block = CutReshape("whatIf", new WhatIfReport(true, false, "m", "n", ["form:x"], false, some, some, some, some, some, [], Shared: some));

        Assert.Equal("n", block["note"]!.GetValue<string>());
        foreach (var count in new[] { "affected", "lost", "reduced", "capped", "failed", "shared" }) Assert.False(block.ContainsKey(count), count);
    }

    [Fact]
    public void ACutDraftEstimateHoldsNoCounts()
    {
        var some = new TypesTokens(2, 7);
        var operation = new DraftOperationRow("op1", "kind", null, "form", "exact", "note", some, some, some, some);
        var block = CutReshape("whatIfDraft", new StructuralWhatIfReport("d", false, "m", "n", [operation], some, some, some, some, some, some, 0, 2, []));

        foreach (var count in new[] { "lost", "reduced", "capped", "failed", "candidates", "mayLose", "wordTypes" }) Assert.False(block.ContainsKey(count), count);
        var row = block["operations"]![0]!.AsObject();
        foreach (var count in new[] { "lost", "reduced", "candidates", "mayLose" }) Assert.False(row.ContainsKey(count), count);
    }

    [Fact]
    public void ACutApprovedComparisonHoldsNoTotals()
    {
        var totals = new ApprovedTotals(1, 1, 0, 0, 1, 1, 0, 0, 0, 0, 1, 1, 1, 1.0, 1.0);
        var block = CutReshape("approved", new ApprovedReport(false, totals, []));

        Assert.False(block.ContainsKey("totals"));
        Assert.True(block.ContainsKey("complete"));
    }

    [Fact]
    public void EntriesNeverCountAWordThatWasNotParsedAsParsed()
    {
        var attested = Attest("file:" + Words(12), maxWords: "4");

        Assert.Equal(4, attested.Header["parsed"]!.GetValue<int>());
        Assert.Equal("4 of 12 words parsed; no attested counts. For all: --max-words all", attested.Partial);
    }
}
