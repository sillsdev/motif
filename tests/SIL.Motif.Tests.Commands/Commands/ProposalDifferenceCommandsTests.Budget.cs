using System.Text;
using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

// The default row of difference produce is short, so a page fills the 8 KB budget and pages to every word.
public sealed partial class ProposalDifferenceCommandsTests
{
    private const int BudgetWords = 150;

    [Fact]
    public void ProduceWithNoLimitFitsTheBudgetAndPagesToEveryListedWordOnce()
    {
        using var fixture = new Fixture(_root, extraWords: BudgetWords, variedExtraWords: true);
        ProposalDifferenceCommands.Produce(fixture.ProduceRequest());
        var everyWord = ProposalDifferenceCommands.Show(new ProposalDifferenceShowRequest(fixture.ProjectPath,
            ProposalId: fixture.ProposalId, Limit: 200)).Value!.Words.Select(word => word.Word).Order(StringComparer.Ordinal).ToArray();

        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = ProposalDifferenceCommands.ProduceRead(fixture.ProduceRequest() with { Cursor = cursor },
                ProposalDifferenceReferences.Human);
            Assert.True(page.Succeeded, page.Refusal?.Message);
            Assert.True(ReadBudget.EmittedBytes(page.Value!) + ReadBudget.EnvelopeReserve <= ReadBudget.Bytes,
                "page " + pages + " is " + ReadBudget.EmittedBytes(page.Value!) + " bytes");
            Assert.Equal(everyWord.Length, page.Value!.MatchingWords);
            seen.AddRange(page.Value.Words.Select(word => word.Word));
            cursor = page.Value.NextCursor;
            pages++;
        }
        while (cursor is not null);

        Assert.True(pages > 1, "the listed words must not fit one 8 KB page");
        Assert.True(everyWord.Length > 40);
        Assert.Equal(everyWord, seen.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void TheCliJsonPagesToEveryWordWithinTheBudget()
    {
        using var fixture = new Fixture(_root, extraWords: BudgetWords, variedExtraWords: true);
        ProposalDifferenceCommands.Produce(fixture.ProduceRequest());
        var everyWord = ProposalDifferenceCommands.Show(new ProposalDifferenceShowRequest(fixture.ProjectPath,
            ProposalId: fixture.ProposalId, Limit: 200)).Value!.Words.Select(word => word.Word).Order(StringComparer.Ordinal).ToArray();
        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            string[] arguments = ["difference", "produce", "--project", fixture.ProjectPath, "--proposal", fixture.ProposalId,
                "--text", fixture.TextId.ToString("D"), "--json"];
            var result = CliInProcess.Run(_root, null, false, cursor is null ? arguments : [.. arguments, "--cursor", cursor]);
            Assert.True(result.ExitCode == 0, result.Error + result.Output);
            Assert.True(Encoding.UTF8.GetByteCount(result.Output) <= ReadBudget.Bytes, "page " + pages + " is over 8 KB");
            var answer = JsonNode.Parse(result.Output)!;
            Assert.Null(answer["words"]!.AsArray()[0]!["facts"]);
            seen.AddRange(answer["words"]!.AsArray().Select(row => row!["word"]!.GetValue<string>()));
            cursor = answer["nextCursor"]?.GetValue<string>();
            pages++;
        }
        while (cursor is not null);

        Assert.True(pages > 1);
        Assert.Equal(everyWord, seen.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AskingForOneWordReturnsItsFactsAndNoSummary()
    {
        using var fixture = new Fixture(_root);

        var page = ProposalDifferenceCommands.ProduceRead(fixture.ProduceRequest() with { Word = "sita" },
            ProposalDifferenceReferences.Human);

        Assert.True(page.Succeeded, page.Refusal?.Message);
        Assert.Null(page.Value!.Summary);
        Assert.Equal("sita", page.Value.Detail!.Word);
        Assert.NotNull(page.Value.Detail.Facts);
        Assert.Equal(2, page.Value.Occurrences!.Total);
        Assert.True(ReadBudget.EmittedBytes(page.Value) + ReadBudget.EnvelopeReserve <= ReadBudget.Bytes);
    }

    [Fact]
    public void ALimitGivenIsExact()
    {
        using var fixture = new Fixture(_root, extraWords: BudgetWords, variedExtraWords: true);

        var page = ProposalDifferenceCommands.ProduceRead(fixture.ProduceRequest() with { Limit = 7 },
            ProposalDifferenceReferences.Human);

        Assert.Equal(7, page.Value!.Words.Count);
        Assert.NotNull(page.Value.NextCursor);
    }
}
