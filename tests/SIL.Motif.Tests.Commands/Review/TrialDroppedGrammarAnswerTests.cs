using System.Text;
using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

/// <summary>What a Trial's answers say when the grammar it parsed had dropped part of the Proposal.</summary>
public sealed class TrialDroppedGrammarAnswerTests
{
    private static string Publish(string project, DroppedGrammar dropped)
    {
        var id = "";
        var result = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, located) =>
        {
            var job = "job/dropped";
            id = ProposalCompareExports.AddTrial(database, located,
                [TrialReadingDeltaTests.Form("same", [8], [8])], jobId: job);
            ProposalCompareExports.RecordCurrentBaseline(database, located);
            ProposalCompareExports.RecordDroppedGrammar(database, job, dropped);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(result.Succeeded, result.Refusal?.Message);
        return id;
    }

    [Fact]
    public void ASummaryOfManyEmptiedTemplatesWithLongNamesStaysWithinTheByteBudget()
    {
        using var fixture = new SqliteProjectFixture();
        var proposal = Publish(fixture.Project, ProposalCompareExports.ManyEmptiedTemplates());

        var answer = ProposalTrialReads.Run(new ProposalTrialRequest(fixture.Project, proposal), TestActors.Person);

        Assert.True(answer.Succeeded, answer.Refusal?.Message);
        Assert.True(Encoding.UTF8.GetByteCount(answer.Value!.Json) <= ProposalTrialRequest.BudgetBytes, answer.Value.Json);
        var summary = JsonNode.Parse(answer.Value.Json)!;
        Assert.Equal("dropped-grammar", (string?)summary["gate"]!["state"]);
        Assert.Contains("compose-retire-affix-template", (string?)summary["gate"]!["reason"]);
        Assert.True(((string)summary["gate"]!["reason"]!).Length < 1000);
        Assert.Equal(DroppedGrammar.MaxFindings, (int)summary["droppedGrammar"]!["count"]!);
        Assert.Equal(DroppedGrammar.BriefFindings, summary["droppedGrammar"]!["introduced"]!.AsArray().Count);
        Assert.Equal(DroppedGrammar.MaxFindings - DroppedGrammar.BriefFindings, (int)summary["droppedGrammar"]!["omitted"]!);
    }

    [Fact]
    public void AnExportedReportLineCarriesTheDroppedGrammarGate()
    {
        using var fixture = new SqliteProjectFixture();
        var proposal = Publish(fixture.Project, ProposalCompareExports.ManyEmptiedTemplates());
        var output = Path.Combine(fixture.Root, "rows.jsonl");

        var answer = ProposalTrialReads.Run(new ProposalTrialRequest(fixture.Project, proposal, Out: output), TestActors.Person);

        Assert.True(answer.Succeeded, answer.Refusal?.Message);
        var row = JsonNode.Parse(File.ReadLines(output).First())!["row"]!;
        Assert.Equal("dropped-grammar", (string?)row["gate"]!["state"]);
        Assert.NotEmpty(row["report"]!["droppedGrammar"]!["introduced"]!.AsArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ACheckWritesNoReceiptWhileTheDroppedGrammarCheckIsNotClean(bool ran)
    {
        using var fixture = new SqliteProjectFixture();
        var proposal = Publish(fixture.Project,
            ran ? ProposalCompareExports.ManyEmptiedTemplates() : DroppedGrammar.NotChecked("no check"));
        var receipt = Path.Combine(fixture.Root, "receipt.json");

        var answer = ProposalTrialReads.Run(
            new ProposalTrialRequest(fixture.Project, proposal, MaxDoubled: 0, WriteReceipt: receipt), TestActors.Person);

        Assert.True(answer.Succeeded, answer.Refusal?.Message);
        Assert.False(File.Exists(receipt), answer.Value!.Json);
    }
}
