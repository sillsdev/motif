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
            "20261223T123818Z", mode);
        var item = new BacklogItemView("BI-1", "Gloss", null, null, null, [], null, null, [], [], false, null, 1, [],
            "closed", null, "done", false, null, null, null, null, null, [], [], null, "", null, "", "", "") { Proposals = [proposal] };

        var text = BacklogRenderer.RenderItem(new BacklogItemResponse(item));

        Assert.Contains($"Trial when applied: tried, result not kept, {words} at 2026-12-23 12:38 UTC", text, StringComparison.Ordinal);
    }
}
