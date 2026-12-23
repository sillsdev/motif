using SIL.Motif.Contract.Responses;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Requests;
using Xunit;
using SIL.Motif.Tests.TestFixtures;

namespace SIL.Motif.Tests.Commands;

/// <summary>Selecting a parse column of the words subject at a grammar state reads the parse, never a blank cell.</summary>
public sealed class WordsParseColumnTests
{
    private static SubjectQueryRequest Request(CorpusParityFixture f, string select, string? sort = null) =>
        new(null, "words", At: "file:" + f.Grammar("now"), Select: select, Sort: sort, Limit: 50, In: "corpus:" + f.Corpus());

    private static System.Text.Json.Nodes.JsonArray Rows(CorpusParityFixture f, SubjectQueryRequest request)
    {
        var outcome = WordsSubject.Run(request, null, TestActors.Person, default, forms => f.Forms(forms with { At = null, GrammarPath = QueryState.FilePathOf(forms.At) }));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!["rows"]!.AsArray();
    }

    [Fact]
    public void ASelectedParseColumnIsReadFromTheParseIndex()
    {
        using var fixture = new CorpusParityFixture();
        var rows = Rows(fixture, Request(fixture, "form,tokens,parse.state,readings"));
        Assert.Equal(CorpusParityFixture.Words.Length, rows.Count);
        Assert.All(rows, row => Assert.NotNull(row!["parseState"]));
        Assert.Equal("parsed", rows.Single(row => (string?)row!["form"] == "solo")!["parseState"]!.GetValue<string>());
        Assert.Equal(2, rows.Single(row => (string?)row!["form"] == "kulishana")!["readings"]!.GetValue<int>());
    }

    [Fact]
    public void ADefaultPageOfAParseReadAsksTheEngineOnceForAPageOfRows()
    {
        using var fixture = new CorpusParityFixture();
        var asked = new List<int?>();
        var request = Request(fixture, "form,parse.state") with { Limit = null };
        var outcome = WordsSubject.Run(request, null, TestActors.Person, default, forms =>
        {
            asked.Add(forms.Limit);
            return fixture.Forms(forms with { At = null, GrammarPath = QueryState.FilePathOf(forms.At) });
        });
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(CorpusParityFixture.Words.Length, outcome.Value!["rows"]!.AsArray().Count);
        Assert.Equal([ResultPaging.MaxLimit + 1], asked);
    }

    [Fact]
    public void AWordsReadWithoutParseColumnsStillAsksTheEngineOnce()
    {
        using var fixture = new CorpusParityFixture();
        var asked = new List<int?>();
        var request = Request(fixture, "form,tokens") with { Limit = null, At = null };
        WordsSubject.Run(request, null, TestActors.Person, default, forms => { asked.Add(forms.Limit); return fixture.Forms(forms); });
        Assert.Single(asked);
    }

    [Fact]
    public void AReadOfTheParseNamesTheLimitsItRanUnder()
    {
        using var fixture = new CorpusParityFixture();
        var request = Request(fixture, "form,parse.state");
        var outcome = WordsSubject.Run(request, null, TestActors.Person, default, forms => fixture.Forms(forms with { At = null, GrammarPath = QueryState.FilePathOf(forms.At) }));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var limits = outcome.Value!["parseLimits"]!.AsObject();
        Assert.Equal(20_000_000, limits["work"]!["work"]!.GetValue<long>());
        Assert.False(string.IsNullOrEmpty((string?)limits["source"]));
    }

    [Fact]
    public void AWordTheBatchWroteNoAnswerForSaysFailedAndNeverNull()
    {
        using var fixture = new CorpusParityFixture();
        var list = Path.Combine(fixture.Folder, "adhoc.tsv");
        File.WriteAllText(list, "solo\t3\nmissing\t1\n");
        var request = Request(fixture, "form,parse.state") with { In = "file:" + list };
        var rows = Rows(fixture, request);
        Assert.Equal("parsed", rows.Single(row => (string?)row!["form"] == "solo")!["parseState"]!.GetValue<string>());
        Assert.Equal("failed", rows.Single(row => (string?)row!["form"] == "missing")!["parseState"]!.GetValue<string>());
    }
}
