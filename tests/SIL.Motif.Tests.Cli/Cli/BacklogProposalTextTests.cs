using SIL.Motif.Cli.Rendering;
using SIL.Motif.Contract.Responses;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>The line <c>backlog show</c> prints for a Proposal.</summary>
public sealed class BacklogProposalTextTests
{
    [Theory]
    [InlineData("", "autonomous", "applied autonomously")]
    [InlineData("", "person", "applied by a person")]
    [InlineData("", "unknown", "applied, who applied it was not recorded")]
    [InlineData("Grace", "autonomous", "applied by Grace (autonomous)")]
    public void AnAppliedProposalNamesWhoAppliedItAndAReadableTime(string user, string mode, string words)
    {
        var proposal = new BacklogProposalItem("id", null, "Stems", "applied", "applied", null, null, null, user,
            "20261223T123818Z", mode, null);
        var text = Render(proposal);

        Assert.Contains($"Trial when applied: tried, result not kept, {words} at 2026-12-23 12:38 UTC", text, StringComparison.Ordinal);
    }

    [Fact]
    public void AStandingReadFromATrialStillSavedIsNotCalledTheOneAtApply()
    {
        var proposal = new BacklogProposalItem("id", null, "Stems", "applied", "applied",
            new TrialStanding(TrialStandingKind.NeedsAnotherTry, null), "job/tried", null, "Grace", "20261223T123818Z", "person", null);

        var text = Render(proposal);

        Assert.Contains("Trial: ", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Trial when applied", text, StringComparison.Ordinal);
    }

    private static string Render(BacklogProposalItem proposal) => BacklogRenderer.RenderItem(new BacklogItemResponse(
        new BacklogItemView("BI-1", "Gloss", null, null, null, [], null, null, [], [], false, null, 1, [],
            "closed", null, "done", false, null, null, null, null, null, [], [], null, "", null, "", "", "") { Proposals = [proposal] }));
}
