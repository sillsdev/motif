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

    [Fact]
    public void SelectingReadingsWithoutAtWarnsThatAGrammarStateIsNeeded()
    {
        using var fixture = new CorpusParityFixture();
        var request = Request(fixture, "form,readings") with { At = null };
        var outcome = WordsSubject.Run(request, null, TestActors.Person, default, forms => fixture.Forms(forms));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var warnings = outcome.Value!["warnings"]!.AsArray().Select(item => item!.GetValue<string>()).ToArray();
        var warning = Assert.Single(warnings);
        Assert.Contains("readings", warning, StringComparison.Ordinal);
        Assert.Contains("--at baseline", warning, StringComparison.Ordinal);
        Assert.Contains("--at <proposalId>", warning, StringComparison.Ordinal);
        Assert.All(outcome.Value["rows"]!.AsArray(), row => Assert.Null(row!["readings"]));
    }

    [Fact]
    public void SelectingParseStateWithoutAtWarnsWhenTheSourceHasNoParseState()
    {
        using var fixture = new CorpusParityFixture();
        var request = Request(fixture, "form,parse.state") with { At = null };
        var outcome = WordsSubject.Run(request, null, TestActors.Person, default, forms => fixture.Forms(forms));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var warning = Assert.Single(outcome.Value!["warnings"]!.AsArray())!.GetValue<string>();
        Assert.Contains("parse.state", warning, StringComparison.Ordinal);
        Assert.Contains("--at baseline", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void SelectingReadingsAndParseStateWithoutAtEmitsOneWarningNamingBoth()
    {
        using var fixture = new CorpusParityFixture();
        var request = Request(fixture, "form,readings,parse.state") with { At = null };
        var outcome = WordsSubject.Run(request, null, TestActors.Person, default, forms => fixture.Forms(forms));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var warning = Assert.Single(outcome.Value!["warnings"]!.AsArray())!.GetValue<string>();
        Assert.Contains("readings", warning, StringComparison.Ordinal);
        Assert.Contains("parse.state", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void SelectingParseStateWithoutAtDoesNotWarnWhenTheSourceCarriesParseState()
    {
        using var fixture = new CorpusParityFixture();
        var list = Path.Combine(fixture.Folder, "with-state.tsv");
        File.WriteAllText(list, "form\ttokens\tparse.state\nsolo\t3\tparsed\n");
        var request = Request(fixture, "form,parse.state") with { At = null, In = "file:" + list };
        var outcome = WordsSubject.Run(request, null, TestActors.Person, default, forms => fixture.Forms(forms));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Null(outcome.Value!["warnings"]);
    }

    [Theory]
    [InlineData("baseline")]
    [InlineData("file")]
    public void SelectingReadingsWithAtEmitsNoMissingAtWarning(string at)
    {
        using var fixture = new CorpusParityFixture();
        var request = Request(fixture, "form,readings") with { At = at == "file" ? "file:" + fixture.Grammar("now") : at };
        var outcome = WordsSubject.Run(request, null, TestActors.Person, default,
            forms => fixture.Forms(forms with { At = null, GrammarPath = at == "file" ? QueryState.FilePathOf(forms.At) : fixture.Grammar("now") }));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Null(outcome.Value!["warnings"]);
    }

    [Fact]
    public void SelectingOnlyFormWithoutAtEmitsNoWarning()
    {
        using var fixture = new CorpusParityFixture();
        var request = Request(fixture, "form") with { At = null };
        var outcome = WordsSubject.Run(request, null, TestActors.Person, default, forms => fixture.Forms(forms));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Null(outcome.Value!["warnings"]);
    }

    [Fact]
    public void SelectingShapeAndReadingsWithoutAtKeepsBothWarnings()
    {
        using var fixture = new CorpusParityFixture();
        var request = Request(fixture, "form,shape,readings") with { At = null };
        var outcome = WordsSubject.Run(request, null, TestActors.Person, default, forms => fixture.Forms(forms));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var warnings = outcome.Value!["warnings"]!.AsArray().Select(item => item!.GetValue<string>()).ToArray();
        Assert.Equal(2, warnings.Length);
        Assert.Contains(warnings, warning => warning.Contains("single code points", StringComparison.Ordinal));
        Assert.Contains(warnings, warning => warning.Contains("readings", StringComparison.Ordinal));
    }

    [Fact]
    public void GroupingByParseStateWithoutAtWarnsWhenTheSourceHasNoParseState()
    {
        using var fixture = new CorpusParityFixture();
        var request = Request(fixture, "") with { At = null, Group = "parse.state", Select = null };
        var outcome = WordsSubject.Run(request, null, TestActors.Person, default, forms => fixture.Forms(forms));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var warning = Assert.Single(outcome.Value!["warnings"]!.AsArray())!.GetValue<string>();
        Assert.Contains("parse.state", warning, StringComparison.Ordinal);
        Assert.Contains("--at baseline", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void SortingByReadingsWithoutAtWarns()
    {
        using var fixture = new CorpusParityFixture();
        var request = Request(fixture, "form") with { At = null, Sort = "readings:desc" };
        var outcome = WordsSubject.Run(request, null, TestActors.Person, default, forms => fixture.Forms(forms));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var warning = Assert.Single(outcome.Value!["warnings"]!.AsArray())!.GetValue<string>();
        Assert.Contains("readings", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void WritingReadingsToOutWithoutAtWarnsInTheReceipt()
    {
        using var fixture = new CorpusParityFixture();
        var outPath = Path.Combine(fixture.Folder, "out.tsv");
        var request = Request(fixture, "form,readings") with { At = null, Out = outPath, Format = "tsv" };
        var output = new SubjectOut(outPath, "tsv", Force: true, Limit: null);
        var outcome = WordsSubject.Run(request, output, TestActors.Person, default, forms => fixture.Forms(forms));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var warning = Assert.Single(outcome.Value!["warnings"]!.AsArray())!.GetValue<string>();
        Assert.Contains("readings", warning, StringComparison.Ordinal);
        Assert.Contains("--at baseline", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void SelectingTwinParseStateWithoutAtWarns()
    {
        using var fixture = new CorpusParityFixture();
        var request = Request(fixture, "form,twin.parse.state") with { At = null, Where = "form ~ \"(.*)i$\"", Twin = ["$1a"] };
        var outcome = WordsSubject.Run(request, null, TestActors.Person, default, forms => fixture.Forms(forms));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var warning = Assert.Single(outcome.Value!["warnings"]!.AsArray())!.GetValue<string>();
        Assert.Contains("twin.parse.state", warning, StringComparison.Ordinal);
        Assert.Contains("--at baseline", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void SelectingNumberedTwinReadingsWithoutAtWarns()
    {
        using var fixture = new CorpusParityFixture();
        var request = Request(fixture, "form,twin1.readings,twin2.parse.state") with { At = null, Where = "form ~ \"(.*)i$\"", Twin = ["$1a", "$1u"] };
        var outcome = WordsSubject.Run(request, null, TestActors.Person, default, forms => fixture.Forms(forms));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var warning = Assert.Single(outcome.Value!["warnings"]!.AsArray())!.GetValue<string>();
        Assert.Contains("twin1.readings", warning, StringComparison.Ordinal);
        Assert.Contains("twin2.parse.state", warning, StringComparison.Ordinal);
        Assert.Contains("--at baseline", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void GroupingByParseStateWithoutAtDoesNotWarnWhenTheSourceCarriesParseState()
    {
        using var fixture = new CorpusParityFixture();
        var list = Path.Combine(fixture.Folder, "with-state-group.tsv");
        File.WriteAllText(list, "form\ttokens\tparse.state\nsolo\t3\tparsed\n");
        var request = Request(fixture, "") with { At = null, Group = "parse.state", Select = null, In = "file:" + list };
        var outcome = WordsSubject.Run(request, null, TestActors.Person, default, forms => fixture.Forms(forms));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Null(outcome.Value!["warnings"]);
    }

    [Fact]
    public void SelectingReadingsAndParseStateWithoutAtNamesOnlyReadingsWhenSourceCarriesParseState()
    {
        using var fixture = new CorpusParityFixture();
        var list = Path.Combine(fixture.Folder, "with-state-mixed.tsv");
        File.WriteAllText(list, "form\ttokens\tparse.state\nsolo\t3\tparsed\n");
        var request = Request(fixture, "form,readings,parse.state") with { At = null, In = "file:" + list };
        var outcome = WordsSubject.Run(request, null, TestActors.Person, default, forms => fixture.Forms(forms));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var warning = Assert.Single(outcome.Value!["warnings"]!.AsArray())!.GetValue<string>();
        Assert.Contains("readings", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("parse.state", warning, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("retire:AaHplvvIG1UkksJpEP9qdg,AaHplwg16_2rCrAEEYq12w", "readings-via")]
    [InlineData("draft:some-draft", "operations")]
    public void SelectingPlusParseWithWhatIfAtIsRefusedInsteadOfReturningBaselineParses(string at, string suggestedColumn)
    {
        using var fixture = new CorpusParityFixture();
        var request = Request(fixture, "form,+parse") with { ProjectPath = fixture.Grammar("now"), At = at };
        var outcome = WordsSubject.Run(request, null, TestActors.Person, default, forms => fixture.Forms(forms));
        Assert.False(outcome.Succeeded);
        Assert.Equal("query.invalid", outcome.Refusal!.Code);
        Assert.Contains(suggestedColumn, outcome.Refusal.Message, StringComparison.Ordinal);
        if (at.StartsWith("draft:", StringComparison.Ordinal))
        {
            Assert.Contains("--at <proposalId>", outcome.Refusal.Message, StringComparison.Ordinal);
            Assert.Contains("--at <proposalId>", outcome.Refusal.Facts["next"], StringComparison.Ordinal);
        }
    }
}
