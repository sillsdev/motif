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
    public void CorpusRefusalsOmitErrorPrefixThroughUnifiedRenderer(string code, string message)
    {
        var refusal = new Refusal(code, FailureReason.NotFound, message);
        var rendered = CommandTextRenderer.Render(CommandOutcome<PromoteGlossAddedResponse>.Refused(refusal), asJson: false);

        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.NotFound), rendered.ExitCode);
        Assert.Equal(message + Environment.NewLine, rendered.Output);
        Assert.DoesNotContain("error: ", rendered.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void NonCorpusRefusalsKeepErrorPrefixAndJsonEnvelope()
    {
        var refusal = new Refusal(RefusalCodes.ProposalNotFound, FailureReason.NotFound, "Proposal 'p1' not found.");
        var text = CliRefusalRenderer.Render(refusal, asJson: false);
        var json = CliRefusalRenderer.Render(refusal, asJson: true);

        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.NotFound), text.ExitCode);
        Assert.Equal("error: Proposal 'p1' not found." + Environment.NewLine, text.Output);
        Assert.Equal(text.ExitCode, json.ExitCode);
        using var document = JsonDocument.Parse(json.Output);
        Assert.Equal(RefusalCodes.ProposalNotFound, document.RootElement.GetProperty("code").GetString());
        Assert.False(document.RootElement.GetProperty("ok").GetBoolean());
    }
}
