using SIL.Motif.Cli.Rendering;
using SIL.Motif.Contract.Responses;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>The line <c>issue show</c> prints for a Proposal.</summary>
public sealed class IssueProposalTextTests
{
    [Theory]
    [InlineData("", "autonomous", "applied autonomously")]
    [InlineData("", "person", "applied by a person")]
    [InlineData("", "unknown", "applied, who applied it was not recorded")]
    [InlineData("Grace", "autonomous", "applied by Grace (autonomous)")]
    public void AnAppliedProposalNamesWhoAppliedItAndAReadableTime(string user, string mode, string words)
    {
        var proposal = new IssueProposalItem("id", null, "Stems", "applied", "applied", null, null, null, user,
            "20261223T123818Z", mode, null);
        var text = Render(proposal);

        Assert.Contains($"Trial when applied: tried, result not kept, {words} at 2026-12-23 12:38 UTC", text, StringComparison.Ordinal);
    }

    [Fact]
    public void AStandingReadFromATrialStillSavedIsNotCalledTheOneAtApply()
    {
        var proposal = new IssueProposalItem("id", null, "Stems", "applied", "applied",
            new TrialStanding(TrialStandingKind.NeedsAnotherTry, null), "job/tried", null, "Grace", "20261223T123818Z", "person", null);

        var text = Render(proposal);

        Assert.Contains("Trial: ", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Trial when applied", text, StringComparison.Ordinal);
    }

    [Fact]
    public void AReceiptTrialWithoutAGateStillReadsAsTheOneWhenApplied()
    {
        var proposal = new IssueProposalItem("id", null, "Stems", "applied", "applied",
            new TrialStanding(TrialStandingKind.Current, null), "job/at-apply",
            new DateTimeOffset(2026, 12, 24, 10, 0, 0, TimeSpan.Zero), "", "20261224T100500Z", "autonomous", null)
            { TrialFromReceipt = true };

        var text = Render(proposal);

        Assert.Contains("Trial when applied: Current, finished 2026-12-24 10:00 UTC, applied autonomously at 2026-12-24 10:05 UTC",
            text, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAppliedProposalWithoutATrialSaysNoneRecordedNotNotTriedYet()
    {
        var proposal = new IssueProposalItem("id", null, "Guide", "applied", "applied",
            new TrialStanding(TrialStandingKind.NotTried, null), null, null, "", "20261224T100500Z", "autonomous", null);

        var text = Render(proposal);

        Assert.Contains("Trial when applied: none recorded, applied autonomously at 2026-12-24 10:05 UTC",
            text, StringComparison.Ordinal);
        Assert.DoesNotContain("Not tried yet", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ALinkedProposalTheStoreDoesNotHoldStillShowsItsIdAsWritten()
    {
        const string id = "AZx-_bcdefghijklmnopqA";

        var text = IssueRenderer.RenderItem(new IssueResponse(new IssueView("BI-1", "Gloss", null, null, null, [], null, null, [], [],
            false, null, 1, [], "open", null, null, false, null, null, null, null, null,
            [new IssueLinkItem("resolves", id, false, null, false, null)],
            [], null, "", null, "", "", "", 1, "record", null, null, [], []) { Proposals = [] }));

        Assert.Contains($"Resolved by {id}", text, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderListShowsTotalsGroupsLabelsAndActiveBlockers()
    {
        var item = new IssueView(
            "BI-2", "Fix suffix", null, null, null, [], null, null, [], [], false, null, 1,
            ["layer:rules", "area:verb"], "open", null, null, true, null, null, null, null, null,
            [
                new IssueLinkItem("blocked-by", "BI-1", false, null, false, null),
                new IssueLinkItem("blocked-by", "BI-9", false, null, true, null),
            ],
            [], null, "person", null, "2026-12-24T10:00:00Z", "person", "2026-12-24T10:00:00Z",
            2, "record", null, null, [], []);
        var response = new IssueListResponse([item], 5, "cursor-1")
        {
            OpenTotal = 4,
            BlockedTotal = 2,
            GroupBy = "layer:",
            Groups = [new IssueGroupCount("layer:rules", 2, 2, 1, 0), new IssueGroupCount("none", 3, 2, 1, 1)],
        };

        var text = IssueRenderer.RenderList(response);

        Assert.Contains("Issues 1 of 5 (4 open, 2 blocked):", text, StringComparison.Ordinal);
        Assert.Contains("Groups (layer:):", text, StringComparison.Ordinal);
        Assert.Contains("layer:rules  2 (2 open, 1 blocked)", text, StringComparison.Ordinal);
        Assert.Contains("(layer:rules, area:verb)", text, StringComparison.Ordinal);
        Assert.Contains("blocked by BI-1", text, StringComparison.Ordinal);
        Assert.DoesNotContain("BI-9", text, StringComparison.Ordinal);
        Assert.Contains("More: --cursor cursor-1", text, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderListShowsGroupsWhenEmptyAndReportsOmittedGroups()
    {
        var text = IssueRenderer.RenderList(new IssueListResponse([], 0, null)
        {
            GroupBy = "layer:",
            Groups = [new IssueGroupCount("layer:phonology", 0, 0, 0, 0)],
            GroupsOmitted = 3,
        });

        Assert.Contains("Issues 0 of 0:", text, StringComparison.Ordinal);
        Assert.Contains("Groups (layer:):", text, StringComparison.Ordinal);
        Assert.Contains("  layer:phonology  0" + Environment.NewLine, text, StringComparison.Ordinal);
        Assert.Contains("... and 3 more group(s) omitted to fit read budget", text, StringComparison.Ordinal);
    }

    [Fact]
    public void OutsideBlockersSayTheyAreNotCheckedAutomaticallyAndGiveTheExactUnlinkCommand()
    {
        var item = new IssueView(
            "BI-7", "Wait on parser", null, null, null, [], null, null, [], [], false, null, 1,
            [], "open", null, null, true, null, null, null, null, null,
            [
                new IssueLinkItem("blocked-by", "pangloss#891", true, null, false, null),
                new IssueLinkItem("blocked-by", "BI-3", false, null, false, null),
                new IssueLinkItem("blocked-by", "motif#100", true, null, true, null),
            ],
            [], null, "person", null, "2026-12-24T10:00:00Z", "person", "2026-12-24T10:00:00Z",
            7, "record", null, null, [], []);

        var shown = IssueRenderer.RenderItem(new IssueResponse(item));
        Assert.Contains(
            "Blocked by pangloss#891 (outside blocker; Motif does not check outside blockers automatically; clear with: motif issue unlink BI-7 --blocked-by pangloss#891)",
            shown, StringComparison.Ordinal);
        Assert.Contains("  Blocked by BI-3" + Environment.NewLine, shown, StringComparison.Ordinal);
        Assert.Contains("  Blocked by motif#100 (cleared)" + Environment.NewLine, shown, StringComparison.Ordinal);

        var listed = IssueRenderer.RenderList(new IssueListResponse([item], 1, null) { OpenTotal = 1, BlockedTotal = 1 });
        Assert.Contains("blocked by pangloss#891 (not checked automatically), BI-3", listed, StringComparison.Ordinal);
        Assert.Contains(
            "Outside blocker pangloss#891: Motif does not check outside blockers automatically; clear with: motif issue unlink BI-7 --blocked-by pangloss#891",
            listed, StringComparison.Ordinal);
        Assert.DoesNotContain("motif#100", listed, StringComparison.Ordinal);

        var proposalMeta = IssueRenderer.RenderProposalMeta(new ProposalMetaResponse(
            new ProposalMetaView("prop-1", [], [new IssueLinkItem("blocked-by", "pangloss#891", true, null, false, null)], true)));
        Assert.Contains(
            "Blocked by pangloss#891 (outside blocker; Motif does not check outside blockers automatically; clear with: motif proposal unlink prop-1 --blocked-by pangloss#891)",
            proposalMeta, StringComparison.Ordinal);

        var projection = new ProposalDetailProjection("prop-1", "draft", "Test", null, null, [])
        {
            Links = [new IssueLinkItem("blocked-by", "pangloss#891", true, null, false, null)],
        };
        var projected = SIL.Motif.Projection.Rendering.ProjectionTextRenderer.Render(projection);
        Assert.Contains(
            "outside blocker; Motif does not check outside blockers automatically; clear with: motif proposal unlink prop-1 --blocked-by pangloss#891",
            projected, StringComparison.Ordinal);
    }

    private static string Render(IssueProposalItem proposal) => IssueRenderer.RenderItem(new IssueResponse(
        new IssueView("BI-1", "Gloss", null, null, null, [], null, null, [], [], false, null, 1, [],
            "closed", null, "done", false, null, null, null, null, null, [], [], null, "", null, "", "", "",
            1, "record", null, null, [], []) { Proposals = [proposal] }));
}
