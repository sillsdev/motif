using System.Text.Json;
using SIL.Motif.Cli.Rendering;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using Xunit;

namespace SIL.Motif.Tests.Cli;

[Trait("MotifTestLevel", "Unit")]
public sealed class CliRefusalRendererTests
{
    [Theory]
    [InlineData(RefusalCodes.CorpusNotFound, "No corpus 'missing' in store.")]
    [InlineData(RefusalCodes.CorpusDocumentNotFound, "No document 'd1' in corpus 'c1'.")]
    [InlineData(RefusalCodes.CorpusBundleInvalid, "Bundle manifest is invalid.")]
    public void CorpusRefusalsOmitErrorPrefixAndRenderThreeLines(string code, string message)
    {
        var refusal = new Refusal(code, FailureReason.NotFound, message);
        var rendered = CommandTextRenderer.Render(CommandOutcome<PromoteGlossAddedResponse>.Refused(refusal), asJson: false);

        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.NotFound), rendered.ExitCode);
        var lines = rendered.Output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.Equal(message, lines[0]);
        Assert.DoesNotContain("error: ", lines[0], StringComparison.Ordinal);
        Assert.StartsWith("Why: ", lines[1], StringComparison.Ordinal);
        Assert.StartsWith("Next: ", lines[2], StringComparison.Ordinal);
    }

    [Fact]
    public void NonCorpusRefusalsKeepErrorPrefixRenderThreeLinesAndPreserveJsonEnvelope()
    {
        var refusal = new Refusal(RefusalCodes.ProposalNotFound, FailureReason.NotFound, "Proposal 'p1' not found.");
        var text = CliRefusalRenderer.Render(refusal, asJson: false);
        var json = CliRefusalRenderer.Render(refusal, asJson: true);

        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.NotFound), text.ExitCode);
        var lines = text.Output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.Equal("error: Proposal 'p1' not found.", lines[0]);
        Assert.StartsWith("Why: ", lines[1], StringComparison.Ordinal);
        Assert.StartsWith("Next: ", lines[2], StringComparison.Ordinal);
        Assert.Equal(text.ExitCode, json.ExitCode);
        using var document = JsonDocument.Parse(json.Output);
        Assert.Equal(RefusalCodes.ProposalNotFound, document.RootElement.GetProperty("code").GetString());
        Assert.False(document.RootElement.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public void EmbeddedNextStepIsPromotedWithoutDuplication()
    {
        var refusal = new Refusal(
            RefusalCodes.StoreRestorePointStale,
            FailureReason.Refused,
            "The project changed since the last Apply. Next: use a FieldWorks backup.");
        var text = CliRefusalRenderer.Render(refusal, asJson: false);

        var lines = text.Output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.Equal("error: The project changed since the last Apply.", lines[0]);
        Assert.StartsWith("Why: ", lines[1], StringComparison.Ordinal);
        Assert.Equal("Next: use a FieldWorks backup.", lines[2]);
    }
}
