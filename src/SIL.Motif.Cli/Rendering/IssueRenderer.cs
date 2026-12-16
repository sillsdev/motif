using System.Text;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Cli.Rendering;

internal static class IssueRenderer
{
    public static string RenderItem(IssueResponse response)
    {
        var item = response.Item;
        var text = new StringBuilder();
        if (response.Note is not null) text.AppendLine(response.Note);
        text.AppendLine($"{item.Id}  {StateWord(item)}{(item.Blocked ? ", blocked" : "")}{(item.Question ? ", question" : "")}  {item.Title}");
        if (item.Intent is not null) text.AppendLine($"  Intent: {item.Intent}");
        if (item.Parent is not null) text.AppendLine($"  Part {item.Position} of {item.Parent}");
        if (item.Scope is not null) text.AppendLine($"  Scope: {item.Scope}");
        if (item.Effect is not null) text.AppendLine($"  Effect: {item.Effect}");
        if (item.Rung is not null) text.AppendLine($"  Rung: {item.Rung}");
        if (item.Words.Count > 0) text.AppendLine("  Words: " + string.Join(", ", item.Words.Select(w => w.Form)));
        if (item.WordSet is not null) text.AppendLine($"  Word set: {item.WordSet}");
        if (item.Labels.Count > 0) text.AppendLine("  Labels: " + string.Join(", ", item.Labels));
        if (item.Answer is not null) text.AppendLine($"  Answer: {item.Answer}{(item.ClosedGuide is null ? "" : " (" + item.ClosedGuide + ")")}");
        if (item.DropReason is not null)
            text.AppendLine($"  Dropped: {item.DropReason}" + (item.SupersededBy is not null ? $" (superseded by {item.SupersededBy})" :
                item.MergedInto is not null ? $" (merged into {item.MergedInto})" : ""));
        foreach (var link in item.Links.Where(link => item.Proposals is null || link.Kind != "resolves"))
            text.AppendLine("  " + LinkText(link));
        foreach (var proposal in item.Proposals ?? []) AppendProposal(text, "  ", proposal);
        foreach (var comment in item.Comments) text.AppendLine($"  Note: {comment}");
        if (item.Rollup is { } rollup) text.AppendLine($"  Children: {rollup.Text}");
        foreach (var child in item.Children) text.AppendLine($"    {child}");
        return text.ToString();
    }

    public static string RenderProposalMeta(ProposalMetaResponse response)
    {
        var text = new StringBuilder();
        if (response.Note is not null) text.AppendLine(response.Note);
        var proposal = response.Proposal;
        text.AppendLine($"{proposal.ProposalId}{(proposal.Blocked ? "  blocked" : "")}");
        if (proposal.Labels.Count > 0) text.AppendLine("  Labels: " + string.Join(", ", proposal.Labels));
        foreach (var link in proposal.Links) text.AppendLine("  " + ProposalLinkText(link));
        return text.ToString();
    }

    /// <summary>A link on a Proposal in words; the Proposal is the subject, so a resolves link reads outward.</summary>
    public static string ProposalLinkText(IssueLinkItem link) =>
        link.Kind == "resolves" ? $"Resolves {link.Ref}" : LinkText(link);

    public static string RenderList(IssueListResponse response)
    {
        if (response.Items.Count == 0) return $"No issues.{Environment.NewLine}";
        var text = new StringBuilder();
        text.AppendLine($"Issues {response.Items.Count} of {response.Total}:");
        foreach (var item in response.Items)
        {
            text.AppendLine($"  {item.Id}  {StateWord(item)}{(item.Blocked ? ", blocked" : "")}  {item.Title}" +
                (item.Rollup is { } rollup ? $"  [{rollup.Text}]" : ""));
            foreach (var proposal in item.Proposals ?? []) AppendProposal(text, "    ", proposal);
        }
        foreach (var warning in response.Warnings ?? []) text.AppendLine($"Warning: {warning}");
        if (response.NextCursor is not null) text.AppendLine($"More: --cursor {response.NextCursor}");
        return text.ToString();
    }

    // One line a Proposal: its name, state, Trial and, once applied, who applied it and when.
    private static void AppendProposal(StringBuilder text, string indent, IssueProposalItem proposal)
    {
        var name = proposal.Name ?? proposal.Label ?? proposal.Id;
        var state = proposal.State == "discarded" ? $"discarded ({proposal.Status})" : proposal.State;
        var applied = proposal.AppliedBy is null ? "" : $", applied by {proposal.AppliedBy} at {proposal.AppliedUtc}";
        text.AppendLine($"{indent}Proposal {name} ({proposal.Id}): {state}, Trial: {CommandTextRenderer.TrialStandingText(proposal.Trial)}{applied}");
    }

    private static string StateWord(IssueView item) => item.Status == "closed"
        ? item.Outcome switch { "done" => "Done", "answered" => "Answered", _ => "Dropped" }
        : item.Stage is null ? "Open" : item.Stage == "draft" ? "Open (Draft)" : "Open (Proposed)";

    private static string LinkText(IssueLinkItem link) => link.Kind switch
    {
        "needs-decision" => link.Cleared
            ? $"Decided by {link.Ref}: {link.Text}{(link.Answer is null ? "" : " -> " + link.Answer)}"
            : $"Needs a decision from {link.Ref}: {link.Text}",
        "resolves" => $"Resolved by {link.Ref}",
        "blocked-by" => link.Cleared ? $"Blocked by {link.Ref} (cleared)" : $"Blocked by {link.Ref}",
        "found-during" => $"Found during {link.Ref}",
        "follow-up-of" => $"Follow-up of {link.Ref}",
        _ => $"Cites {link.Ref}",
    };
}
