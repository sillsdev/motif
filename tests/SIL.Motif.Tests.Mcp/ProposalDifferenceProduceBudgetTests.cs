using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Mcp;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

/// <summary><c>motif_difference_produce</c> with no limit answers short rows that fill the 8 KB budget and page to every word.</summary>
[Trait("MotifTestLevel", "Unit")]
public sealed class ProposalDifferenceProduceBudgetTests
{
    private const int Words = 400;

    private static HumanAgreementFacts Side() =>
        new(HumanAgreementEvidenceAvailability.Available, HumanAgreementSearchCompletion.Complete, [],
            HumanAgreementApprovalState.ApprovedUnique, 1, 1, 1, [], [], [], [], [], [], [],
            HumanAgreementSpellingAcceptance.NotApplicable, []);

    private static ProposalDifferenceSummary Summary()
    {
        var pin = new ProposalDifferenceSidePin("1.0.0", "sha256:" + new string('p', 64), "sha256:" + new string('g', 64), "selection",
            "sha256:" + new string('s', 64), "tokeniser", "1");
        return new("difference/1", "proposal/1", "job/1", "assessment/b", "assessment/a", "text/1", "Title", "baseline/1",
            new ProposalDifferencePolicy(), Words, Words, 0, 1, 0, 0, [], [], "parsimony", null, pin, pin, [], 0, [],
            "2026-10-31T00:00:00Z");
    }

    private static ProposalDifferenceWord Word(int index) => new("w" + index.ToString("D4"), 1 + index % 5, "no-parse", "approved-unique", [],
        [ProposalDifferenceBucket.ImprovedUnique],
        new ProposalDifferenceCaseFacts(new ProposalDifferencePolicy(), Side(), Side(), true, [], [], [], [], [], []));

    [Fact]
    public void ProduceWithNoLimitPagesToEveryWordWithinTheBudgetThroughTheServerResultPath()
    {
        var tool = MotifMcpServer.Expose(ToolProfile.Load("full")).Single(candidate => candidate.Name == "motif_difference_produce");
        Assert.True(tool.Tool.PagesByBudget);
        var everyWord = Enumerable.Range(0, Words).Select(Word).ToArray();
        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var request = new ProposalDifferenceProduceRequest("p.fwdata", "proposal/1", Guid.NewGuid().ToString("D"), Cursor: cursor);
            var offset = request.CursorOffset();
            var read = new ProposalDifferenceResponse(Summary(), everyWord.Skip(offset).Take(200).ToArray(), Words, null, true);
            var served = MotifMcpServer.Success(tool, ToolOutcome.From(SIL.Motif.Contract.Commands.CommandOutcome<ProposalDifferenceProduceResponse>.Success(ProposalDifferenceCommands.Page(read, request))), new JsonObject());
            var text = string.Concat(served.Content.OfType<TextContentBlock>().Select(block => block.Text));
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(text) <= 8192, "page " + pages + " is over 8 KB");
            var result = JsonNode.Parse(served.StructuredContent!.Value.GetRawText())!["result"]!;
            Assert.Null(result["words"]!.AsArray()[0]!["facts"]);
            seen.AddRange(result["words"]!.AsArray().Select(word => word!["word"]!.GetValue<string>()));
            cursor = result["nextCursor"]?.GetValue<string>();
            pages++;
        }
        while (cursor is not null);

        Assert.True(pages > 1);
        Assert.Equal(everyWord.Select(word => word.Word), seen);
    }

    [Fact]
    public void OneWordWithHugeEvidenceAndFactsStaysWithinTheBudgetThroughTheServerResultPath()
    {
        var tool = MotifMcpServer.Expose(ToolProfile.Load("full")).Single(candidate => candidate.Name == "motif_difference_produce");
        var identity = new HumanAgreementProducedIdentity([new HumanAgreementProducedMorph(new string('f', 80), new string('m', 80), null, null)]);
        var word = Word(1);
        var huge = word with
        {
            Facts = word.Facts with { ObservedBefore = Enumerable.Repeat(identity, 300).ToArray() },
            Evidence = Enumerable.Range(0, 300).Select(n => new ProposalDifferenceWordEvidence("subject-" + n, "level", "tier", "agent", "approves")).ToArray(),
        };
        var request = new ProposalDifferenceProduceRequest("p.fwdata", "proposal/1", Guid.NewGuid().ToString("D"), Word: huge.Word);
        var read = new ProposalDifferenceResponse(Summary(), [huge], 1, null, true);

        var served = MotifMcpServer.Success(tool, ToolOutcome.From(SIL.Motif.Contract.Commands.CommandOutcome<ProposalDifferenceProduceResponse>.Success(ProposalDifferenceCommands.Page(read, request))), new JsonObject());
        var text = string.Concat(served.Content.OfType<TextContentBlock>().Select(block => block.Text));

        Assert.True(System.Text.Encoding.UTF8.GetByteCount(text) <= 8192, "answer is " + System.Text.Encoding.UTF8.GetByteCount(text) + " bytes");
        var result = JsonNode.Parse(served.StructuredContent!.Value.GetRawText())!["result"]!;
        Assert.True(result["detailNotShown"]!["observedBefore"]!.GetValue<int>() > 0);
        Assert.True(tool.Tool.InputSchema.ToJsonString().Contains("\"saved\"", StringComparison.Ordinal));
    }
}
