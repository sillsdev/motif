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

    [Fact]
    public void RestorePointMissingGivesActionableNextNotIdLookupHint()
    {
        var refusal = new Refusal(RefusalCodes.StoreRestorePointMissing, FailureReason.NotFound, "There is no restore point.");
        var lines = CliRefusalRenderer.Render(refusal, asJson: false).Output
            .Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(3, lines.Length);
        Assert.Contains("store restore", lines[2], StringComparison.Ordinal);
        Assert.DoesNotContain("Check the id or name", lines[2], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HostRefusalCodes.CliUnexpected, FailureReason.InternalError)]
    [InlineData(HostRefusalCodes.CliOutOfMemory, FailureReason.Refused)]
    public void FallbackRefusalsDoNotDuplicateWhyAndNext(string code, FailureReason reason)
    {
        var refusal = new Refusal(code, reason, "Something failed.");
        var lines = CliRefusalRenderer.Render(refusal, asJson: false).Output
            .Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(3, lines.Length);
        Assert.NotEqual(lines[1]["Why: ".Length..], lines[2]["Next: ".Length..]);
    }

    [Fact]
    public void HumanOnlyRefusalPreservesAskThePersonSteering()
    {
        var refusal = new Refusal(RefusalCodes.AgentHumanOnly, FailureReason.Refused, "Command 'undo' is for a person.");
        var lines = CliRefusalRenderer.Render(refusal, asJson: false).Output
            .Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(3, lines.Length);
        Assert.Contains("Ask the person", lines[2], StringComparison.Ordinal);
    }
}
