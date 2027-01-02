using SIL.Motif.Cli.Rendering;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Composers;
using Xunit;

namespace SIL.Motif.Tests.Cli;

public sealed class ProposalTextFindingsRenderingTests
{
    private static readonly TextFinding Missing = new("fwmd.link.not-found", 1, 9, "'/lexicon/entry-9' matches no object of this project.");

    [Fact]
    public void ARationaleWithFindingsSaysItCannotBeFinalizedAndListsEachWithItsPlace()
    {
        var text = ProposalTextRenderer.RenderTextChanged(
            new ProposalTextChangedResponse("p-1", "rationale", "2026-11-10T00:00:00Z", false) { Findings = [Missing] });

        Assert.Contains("cannot be finalized", text, StringComparison.Ordinal);
        Assert.Contains("1:9 fwmd.link.not-found", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ACommentWithFindingsListsThemAndACleanTextSaysNothingMore()
    {
        var withFindings = ProposalTextRenderer.RenderCommentChanged(
            new ProposalCommentChangedResponse("p-1", 3, "added", false) { Findings = [Missing] });
        var clean = ProposalTextRenderer.RenderCommentChanged(new ProposalCommentChangedResponse("p-1", 3, "added", false));

        Assert.Contains("1:9 fwmd.link.not-found", withFindings, StringComparison.Ordinal);
        Assert.Equal($"Comment 3 added on Proposal p-1.{Environment.NewLine}", clean);
    }

    [Fact]
    public void RenderTextCheckReportsCleanNormalizedAndWarnings()
    {
        var clean = ProposalTextRenderer.RenderTextCheck(
            new ProposalTextCheckResponse(true, [], [], "Plain.", false));
        var normalized = ProposalTextRenderer.RenderTextCheck(
            new ProposalTextCheckResponse(true, [], ["line 2: bad block"], "Why:\n\n- a", true));

        Assert.Equal($"Rationale is clean.{Environment.NewLine}", clean);
        Assert.Contains("would be normalized", normalized, StringComparison.Ordinal);
        Assert.Contains("warning: line 2: bad block", normalized, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderComposedOperationsPrintsToExceptionFeaturesOverwriteAsAWarningWithoutSlotHeader()
    {
        const string msaId = "00000000-0000-0000-0000-000000000001";
        const string warning =
            "This derivational affix (00000000-0000-0000-0000-000000000001) had no To Exception Features, " +
            "and stems in the project carry exception features. Non-empty To Exception Features replace " +
            "(overwrite) the stem's existing exception features in PanGloss rather than adding to them, " +
            "so derived forms will lose those stem features. Check affected stems in a Trial before Apply.";
        var rendered = ProposalTextRenderer.RenderComposedOperations(new ComposedOperationsResponse(
            "d-1", "AddExceptionFeatures", [], 1,
            [new ComposedRelatedObject(ToExceptionFeaturesOverwriteWarning.Kind, msaId, warning)]));

        Assert.Contains($"Warning: {warning}", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("The changed slot is used by:", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain($"({msaId}){Environment.NewLine}", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderComposedOperationsAndBatchPrintSenseDescendantCountsWithoutSlotHeader()
    {
        const string senseId = "00000000-0000-0000-0000-000000000002";
        var related = new[] { new ComposedRelatedObject(DeleteSenseComposer.DescendantsKind, senseId, "Deleted with 2 sub-sense(s) and 3 example(s)") };

        var single = ProposalTextRenderer.RenderComposedOperations(new ComposedOperationsResponse(
            "d-1", "DeleteSense", [], 1, related));
        Assert.Contains($"Deleted with 2 sub-sense(s) and 3 example(s) ({senseId})", single, StringComparison.Ordinal);
        Assert.DoesNotContain("The changed slot is used by:", single, StringComparison.Ordinal);

        var batch = ProposalTextRenderer.RenderComposedBatch(new ComposedBatchResponse(
            "d-1", [new ComposedIntentResult(0, "compose-delete-sense", "DeleteSense", [], related)], 1));
        Assert.Contains($"    Deleted with 2 sub-sense(s) and 3 example(s) ({senseId})", batch, StringComparison.Ordinal);
    }
}
