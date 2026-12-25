using System.Text.Json;
using SIL.Motif.Cli.Rendering;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using Xunit;

namespace SIL.Motif.Tests.Cli;

[Trait("MotifTestLevel", "Unit")]
public sealed class ReopenedRenderTests
{
    [Fact]
    public void ReopenedProposalRendersAsTextThroughTheCommandRenderer()
    {
        var outcome = CommandOutcome<ReopenedResponse>.Success(
            new ReopenedResponse("proposal/abc", "review/proposal/abc", "sha256:deadbeef", 2));

        var result = CommandTextRenderer.Render(outcome, asJson: false);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(ProposalCommandRenderer.Render(outcome, asJson: false).Output, result.Output);
        Assert.Contains("Reopened Proposal proposal/abc for editing as draft 'review/proposal/abc'.",
            result.Output, StringComparison.Ordinal);
        Assert.Contains("currentIntentDigest: sha256:deadbeef", result.Output, StringComparison.Ordinal);
        Assert.Contains("operations:          2", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ReopenedProposalWithoutDigestOmitsDigestLineAndKeepsJsonShape()
    {
        var outcome = CommandOutcome<ReopenedResponse>.Success(
            new ReopenedResponse("proposal/abc", "draft-a", null, 1));

        var text = CommandTextRenderer.Render(outcome, asJson: false);
        Assert.Equal(0, text.ExitCode);
        Assert.DoesNotContain("currentIntentDigest", text.Output, StringComparison.Ordinal);

        var json = CommandTextRenderer.Render(outcome, asJson: true);
        Assert.Equal(0, json.ExitCode);
        using var document = JsonDocument.Parse(json.Output);
        Assert.Equal("proposal/abc", document.RootElement.GetProperty("proposalId").GetString());
        Assert.Equal("draft-a", document.RootElement.GetProperty("draftName").GetString());
        Assert.Equal(1, document.RootElement.GetProperty("operationCount").GetInt32());
    }
}
