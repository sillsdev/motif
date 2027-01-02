using System.Globalization;
using System.Text;
using SIL.Motif.Contract.Requests;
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
        text.AppendLine(item.Size is not { } size ? "  Size: none" : $"  Size: {size} running word(s), " +
            (item.SizeCorpus is { } corpus ? $"counted in {corpus}"
                : item.SizeFrom == "label" ? "from size label" : "given by hand"));
        if (item.Rung is not null) text.AppendLine($"  Rung: {item.Rung}");
        if (item.Words.Count > 0) text.AppendLine("  Words: " + string.Join(", ", item.Words.Select(w => w.Form)));
        if (item.WordSet is not null) text.AppendLine($"  Word set: {item.WordSet}");
        if (item.Labels.Count > 0) text.AppendLine("  Labels: " + string.Join(", ", item.Labels));
        if (item.Answer is not null) text.AppendLine($"  Answer: {item.Answer}{(item.ClosedGuide is null ? "" : " (" + item.ClosedGuide + ")")}");
        if (item.DropReason is not null)
            text.AppendLine($"  Dropped: {item.DropReason}" + (item.SupersededBy is not null ? $" (superseded by {item.SupersededBy})" :
                item.MergedInto is not null ? $" (merged into {item.MergedInto})" : ""));
        // A Proposal's own line carries its id; one the store does not hold has no such line, so its link stays.
        foreach (var link in item.Links.Where(link => link.Kind != "resolves" || item.Proposals?.Any(p => p.Id == link.Ref) != true))
            text.AppendLine("  " + LinkText(link, "issue", item.Id));
        foreach (var proposal in item.Proposals ?? []) AppendProposal(text, "  ", proposal);
        foreach (var comment in item.Comments) text.AppendLine($"  Note: {comment}");
        if (item.FiledBy is not null) text.AppendLine($"  Filed by: {item.FiledBy}");
        if (item.Rollup is { } rollup) text.AppendLine($"  Children: {rollup.Text}");
        foreach (var child in item.Children) text.AppendLine($"    {child}");
        foreach (var finding in item.Findings) text.AppendLine($"  Warning: {finding.Message}");
        return text.ToString();
    }

    public static string RenderProposalMeta(ProposalMetaResponse response)
    {
        var text = new StringBuilder();
        if (response.Note is not null) text.AppendLine(response.Note);
        var proposal = response.Proposal;
        text.AppendLine($"{proposal.ProposalId}{(proposal.Blocked ? "  blocked" : "")}");
        if (proposal.Labels.Count > 0) text.AppendLine("  Labels: " + string.Join(", ", proposal.Labels));
        foreach (var link in proposal.Links) text.AppendLine("  " + ProposalLinkText(link, proposal.ProposalId));
        return text.ToString();
    }

    /// <summary>A link on a Proposal in words; the Proposal is the subject, so a resolves link reads outward.</summary>
    public static string ProposalLinkText(IssueLinkItem link, string? proposalId = null) =>
        (link.Kind == "resolves" ? $"Resolves {link.Ref}" : LinkText(link, "proposal", proposalId)) +
        (link.NotInProject ? " (not in this project)" : "");

    public static string RenderList(IssueListResponse response)
    {
        if (response.Items.Count == 0 && response.Groups is null) return $"No issues.{Environment.NewLine}";
        var text = new StringBuilder();
        var summary = response.Total > 0 ? $" ({response.OpenTotal} open, {response.BlockedTotal} blocked)" : "";
        text.AppendLine($"Issues {response.Items.Count} of {response.Total}{summary}:");
        if (response.Groups is { Count: > 0 } groups || response.GroupsOmitted > 0)
        {
            text.AppendLine($"Groups ({response.GroupBy}):");
            foreach (var group in response.Groups ?? [])
            {
                var detail = group.Total == 0 ? "" : $" ({group.Open} open{(group.Blocked > 0 ? $", {group.Blocked} blocked" : "")})";
                text.AppendLine($"  {group.Group}  {group.Total}{detail}");
            }
            if (response.GroupsOmitted > 0)
                text.AppendLine($"  ... and {response.GroupsOmitted} more group(s) omitted to fit read budget");
        }
        foreach (var item in response.Items)
        {
            var labels = item.Labels.Count > 0 ? $"  ({string.Join(", ", item.Labels)})" : "";
            var outsideBlockers = item.Blocked
                ? item.Links.Where(link => link.Kind == "blocked-by" && !link.Cleared && link.External).ToArray()
                : [];
            var blockers = item.Blocked
                ? item.Links.Where(link => link.Kind == "blocked-by" && !link.Cleared)
                    .Select(link => link.External ? $"{link.Ref} (not checked automatically)" : link.Ref).ToArray()
                : [];
            var blockedBy = blockers.Length > 0 ? $"  blocked by {string.Join(", ", blockers)}" : "";
            var size = item.Size is null ? "  size none" : $"  size {item.Size} ({item.SizeFrom})";
            text.AppendLine($"  {item.Id}  {StateWord(item)}{(item.Blocked ? ", blocked" : "")}  {item.Title}" + size +
                (item.Rollup is { } rollup ? $"  [{rollup.Text}]" : "") + labels + blockedBy);
            foreach (var outside in outsideBlockers)
                text.AppendLine($"    Outside blocker {outside.Ref}: Motif does not check outside blockers automatically; clear with: motif issue unlink {item.Id} --blocked-by {outside.Ref}");
            foreach (var proposal in item.Proposals ?? []) AppendProposal(text, "    ", proposal);
        }
        foreach (var message in response.Items.SelectMany(item => item.Findings).Select(finding => finding.Message).Distinct(StringComparer.Ordinal))
            text.AppendLine($"Warning: {message}");
        if (response.NextCursor is not null) text.AppendLine($"More: --cursor {response.NextCursor}");
        return text.ToString();
    }

    // One line a Proposal: its name, state, Trial and, once applied, who applied it and when.
    private static void AppendProposal(StringBuilder text, string indent, IssueProposalItem proposal)
    {
        var name = proposal.Name ?? proposal.Label ?? proposal.Id;
        var state = proposal.State == "discarded" ? $"discarded ({proposal.Status})" : proposal.State;
        var applying = proposal.State == "applied";
        // A standing read from a Trial that is still saved is today's; one kept in the Receipt is from the Apply.
        var atApply = applying && (proposal.TrialFromReceipt || proposal.Trial is null or { Kind: TrialStandingKind.NotTried });
        var trial = (atApply ? "Trial when applied: " : "Trial: ") + (proposal.Trial switch
            {
                null => "tried, result not kept",
                { Kind: TrialStandingKind.NotTried } when applying => "none recorded",
                var standing => AssessmentTextRenderer.TrialStandingText(standing),
            }) +
            (proposal.TrialGate is { } gate ? $", gate {gate}" : "") +
            (proposal.TrialCompletedUtc is { } finished ? $", finished {Minute(finished)}" : "");
        var applied = proposal.AppliedUtc is null ? "" : $", {AppliedBy(proposal)} at {ReadableTime(proposal.AppliedUtc)}";
        text.AppendLine($"{indent}Proposal {name} ({proposal.Id}): {state}, {trial}{applied}");
        if (proposal.Forced is { } force) text.Append(SIL.Motif.Projection.Rendering.ProjectionTextRenderer.ForcedText(force, indent + "  "));
    }

    private static string AppliedBy(IssueProposalItem proposal)
    {
        var mode = ApplyModes.IsKnown(proposal.AppliedMode) ? proposal.AppliedMode : null;
        if (!string.IsNullOrWhiteSpace(proposal.AppliedBy))
            return $"applied by {proposal.AppliedBy}" + (mode is null ? "" : $" ({mode})");
        return mode == ApplyModes.Autonomous ? "applied autonomously" :
            mode == ApplyModes.Person ? "applied by a person" : "applied, who applied it was not recorded";
    }

    private static string Minute(DateTimeOffset time) =>
        time.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);

    // The applied log writes the compact form; a time in any other form is shown as it was stored.
    private static string ReadableTime(string stored) =>
        DateTimeOffset.TryParseExact(stored, ["yyyyMMdd'T'HHmmss'Z'", "yyyy-MM-dd'T'HH:mm:ssK"], CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var time) ? Minute(time) : stored;

    private static string StateWord(IssueView item) => item.Status == "closed"
        ? item.Outcome switch { "done" => "Done", "answered" => "Answered", _ => "Dropped" }
        : item.Stage is null ? "Open" : item.Stage == "draft" ? "Open (Draft)" : "Open (Proposed)";

    private static string LinkText(IssueLinkItem link, string? ownerVerb = null, string? ownerId = null) => link.Kind switch
    {
        "needs-decision" => link.Cleared
            ? $"Decided by {link.Ref}: {link.Text}{(link.Answer is null ? "" : " -> " + link.Answer)}"
            : $"Needs a decision from {link.Ref}: {link.Text}",
        "resolves" => $"Resolved by {link.Ref}",
        "blocked-by" => link.Cleared
            ? $"Blocked by {link.Ref} (cleared)"
            : link.External
                ? $"Blocked by {link.Ref} (outside blocker; Motif does not check outside blockers automatically; clear with: motif {ownerVerb ?? "issue"} unlink {ownerId ?? "<id>"} --blocked-by {link.Ref})"
                : $"Blocked by {link.Ref}",
        "found-during" => $"Found during {link.Ref}",
        "follow-up-of" => $"Follow-up of {link.Ref}",
        _ => $"Cites {link.Ref}",
    };
}
