namespace SIL.Motif.Commands.Requests;

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version, recorded with the call.</param>
/// <param name="Person">A name the person writing gives; recorded in the project, never the account name.</param>
/// <param name="Title">The title of the item.</param>
/// <param name="Intent">What the change is for, in words.</param>
/// <param name="Parent">The parent item, as <c>BI-n</c>.</param>
/// <param name="At">The place among the parent's children, from 1; the end when left out.</param>
/// <param name="Scope">The scope, such as a slot or class.</param>
/// <param name="WordSet">A saved word set id naming the target words.</param>
/// <param name="Words">Target words.</param>
/// <param name="Effect"><c>gain</c>, <c>change</c> or <c>lose</c>: what the change should do to the target words.</param>
/// <param name="Rung">The mechanism-ladder rung planned, from 1.</param>
/// <param name="Guide">A Guide section the item cites, as section number; kept as a link.</param>
/// <param name="Labels">Labels to put on the item; each must be defined.</param>
/// <param name="BlockedBy">Items or external references that block it, such as <c>BI-3</c> or <c>pangloss#891</c>.</param>
/// <param name="Cites">Free-text citations.</param>
/// <param name="Question">Whether the item is a question to answer rather than a change to make.</param>
/// <param name="RungTried">Lower mechanism-ladder rungs already tried, each from 1.</param>
/// <param name="Interpretation">Required from an agent: how it read the request and what it did; recorded as a dated comment on the issue.</param>
/// <param name="Number">The number to give the issue, so one kept from before keeps it; the next free number when left out.</param>
public sealed record AddIssueRequest(
    string FwDataPath, string ProductVersion, string Title, string? Intent = null, string? Parent = null, int? At = null,
    string? Scope = null, string? WordSet = null, IReadOnlyList<string>? Words = null, string? Effect = null, int? Rung = null,
    string? Guide = null, IReadOnlyList<string>? Labels = null, IReadOnlyList<string>? BlockedBy = null,
    IReadOnlyList<string>? Cites = null, bool Question = false, IReadOnlyList<int>? RungTried = null, string? Interpretation = null,
    string? Person = null, int? Number = null);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version, recorded with the call.</param>
/// <param name="Open">Only open items.</param>
/// <param name="Closed">Only closed items.</param>
/// <param name="Outcome">Only closed items with this outcome: <c>done</c>, <c>answered</c> or <c>dropped</c>.</param>
/// <param name="Question">Only questions.</param>
/// <param name="NeedsDecision">Only items with an open needs-decision link; a role narrows it to that role, <c>any</c> or empty keeps every role.</param>
/// <param name="Stage">Only open items at this stage: <c>draft</c> or <c>proposed</c>.</param>
/// <param name="Label">Only items with this label.</param>
/// <param name="Parent">Only the direct children of this item.</param>
/// <param name="Blocked">Only items an open blocker holds.</param>
/// <param name="BlockedBy">Only items with an open blocked-by link to this reference.</param>
/// <param name="FoundDuring">Only items with a found-during link to this item or Proposal.</param>
/// <param name="Cursor">The next-page cursor a previous page returned.</param>
/// <param name="Limit">The page size; null fills the page with as many items as fit the 8 KB read budget.</param>
/// <param name="GroupBy">Optional label prefix to group totals by (for example <c>layer:</c>), in a fixed order with <c>multiple</c> and <c>none</c>.</param>
/// <param name="WithoutFinalizeFiled">Leave out the issues <c>proposal finalize</c> filed to track a Proposal.</param>
public sealed record ListIssuesRequest(
    string FwDataPath, string ProductVersion, bool Open = false, bool Closed = false, string? Outcome = null, bool Question = false,
    string? NeedsDecision = null, string? Stage = null, string? Label = null, string? Parent = null, bool Blocked = false,
    string? BlockedBy = null, string? FoundDuring = null, string? Cursor = null, int? Limit = null, string? GroupBy = null,
    bool WithoutFinalizeFiled = false);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version, recorded with the call.</param>
/// <param name="ItemId">The item, as <c>BI-n</c>.</param>
public sealed record ShowIssueRequest(string FwDataPath, string ProductVersion, string ItemId);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version, recorded with the call.</param>
/// <param name="ItemId">The item, as <c>BI-n</c>.</param>
/// <param name="Title">A new title.</param>
/// <param name="Intent">A new intent.</param>
/// <param name="Scope">A new scope.</param>
/// <param name="Parent">A new parent, as <c>BI-n</c>.</param>
/// <param name="NoParent">Make the item a root.</param>
/// <param name="At">A new place among the parent's children.</param>
/// <param name="Rung">A new planned rung.</param>
/// <param name="Guide">A Guide section to cite, as section number; kept as a link.</param>
/// <param name="RungTried">The tried rungs, replacing the issue's list; null leaves it.</param>
/// <param name="ClearFiledBy">Remove the mark that <c>proposal finalize</c> filed the issue, once it has become a planned one.</param>
/// <param name="Interpretation">Required from an agent: how it read the request and what it did; recorded as a dated comment on the issue.</param>
/// <param name="Person">A person's name to record on the write; an agent cannot give it.</param>
public sealed record EditIssueRequest(
    string FwDataPath, string ProductVersion, string ItemId, string? Title = null, string? Intent = null, string? Scope = null,
    string? Parent = null, bool NoParent = false, int? At = null, int? Rung = null, string? Guide = null,
    IReadOnlyList<int>? RungTried = null, bool ClearFiledBy = false, string? Interpretation = null, string? Person = null);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version, recorded with the call.</param>
/// <param name="ItemId">The item, as <c>BI-n</c>.</param>
/// <param name="Done">Close the item as Done by hand, when no Proposal resolves it.</param>
/// <param name="Answer">The answer, which closes the item as Answered.</param>
/// <param name="Guide">The Guide section an answer cites, as section number.</param>
/// <param name="Drop">The reason, which closes the item as Dropped.</param>
/// <param name="SupersededBy">With a drop: the item that replaces this one.</param>
/// <param name="MergedInto">With a drop: the item this one was merged into.</param>
/// <param name="Cascade">Also close the open children, dropping each with the same reason.</param>
/// <param name="Interpretation">Required from an agent: how it read the request and what it did; recorded as a dated comment on the issue.</param>
/// <param name="Person">A person's name to record on the write; an agent cannot give it.</param>
public sealed record CloseIssueRequest(
    string FwDataPath, string ProductVersion, string ItemId, bool Done = false, string? Answer = null, string? Guide = null, string? Drop = null,
    string? SupersededBy = null, string? MergedInto = null, bool Cascade = false, string? Interpretation = null,
    string? Person = null);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version, recorded with the call.</param>
/// <param name="ItemId">The item, as <c>BI-n</c>.</param>
/// <param name="Labels">Labels to put on the item: one word each, such as area:verb.</param>
/// <param name="Interpretation">Required from an agent: how it read the request and what it did; recorded as a dated comment on the issue.</param>
/// <param name="Person">A person's name to record on the write; an agent cannot give it.</param>
public sealed record AddIssueLabelRequest(string FwDataPath, string ProductVersion, string ItemId, IReadOnlyList<string> Labels, string? Interpretation = null,
    string? Person = null);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version, recorded with the call.</param>
/// <param name="ItemId">The item, as <c>BI-n</c>.</param>
/// <param name="Labels">Labels to take off the item.</param>
/// <param name="Interpretation">Required from an agent: how it read the request and what it did; recorded as a dated comment on the issue.</param>
/// <param name="Person">A person's name to record on the write; an agent cannot give it.</param>
public sealed record RemoveIssueLabelRequest(string FwDataPath, string ProductVersion, string ItemId, IReadOnlyList<string> Labels, string? Interpretation = null,
    string? Person = null);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version, recorded with the call.</param>
/// <param name="ItemId">The item, as <c>BI-n</c>.</param>
/// <param name="BlockedBy">An item or external reference that blocks it.</param>
/// <param name="FoundDuring">The item, or Proposal id, the item was found during.</param>
/// <param name="FollowUpOf">The item this one follows up.</param>
/// <param name="ResolvedBy">A Draft name or Proposal id that resolves the item: the item is Done when that Proposal is applied.</param>
/// <param name="Guide">A Guide section the item cites, as section number.</param>
/// <param name="NeedsDecision">The role that has to decide, such as <c>owner</c>; needs <paramref name="Question"/>.</param>
/// <param name="Question">With needs-decision: the question the role decides.</param>
/// <param name="Interpretation">Required from an agent: how it read the request and what it did; recorded as a dated comment on the issue.</param>
/// <param name="Person">A person's name to record on the write; an agent cannot give it.</param>
public sealed record LinkIssueRequest(
    string FwDataPath, string ProductVersion, string ItemId, string? BlockedBy = null, string? FoundDuring = null,
    string? FollowUpOf = null, string? ResolvedBy = null, string? Guide = null, string? NeedsDecision = null, string? Question = null,
    string? Interpretation = null, string? Person = null);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version, recorded with the call.</param>
/// <param name="ItemId">The item, as <c>BI-n</c>.</param>
/// <param name="BlockedBy">The blocker to remove; an external one is cleared this way.</param>
/// <param name="FoundDuring">The found-during link to remove.</param>
/// <param name="FollowUpOf">The follow-up-of link to remove.</param>
/// <param name="ResolvedBy">The Proposal whose resolves link to remove.</param>
/// <param name="Guide">The Guide link to remove.</param>
/// <param name="NeedsDecision">The role whose decision is now made; <c>any</c> or empty clears every open one.</param>
/// <param name="Answer">With needs-decision: the decision, recorded on the cleared link.</param>
/// <param name="Interpretation">Required from an agent: how it read the request and what it did; recorded as a dated comment on the issue.</param>
/// <param name="Person">A person's name to record on the write; an agent cannot give it.</param>
public sealed record UnlinkIssueRequest(
    string FwDataPath, string ProductVersion, string ItemId, string? BlockedBy = null, string? FoundDuring = null,
    string? FollowUpOf = null, string? ResolvedBy = null, string? Guide = null, string? NeedsDecision = null, string? Answer = null,
    string? Interpretation = null, string? Person = null);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version, recorded with the call.</param>
/// <param name="ItemId">The issue, as <c>BI-n</c>; any issue, not only the caller's own.</param>
/// <param name="Text">The comment, kept as a dated paragraph in the issue's Discussion.</param>
/// <param name="Person">A person's name to record on the write; an agent cannot give it.</param>
public sealed record CommentIssueRequest(string FwDataPath, string ProductVersion, string ItemId, string Text, string? Person = null);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version, recorded with the call.</param>
/// <param name="Changes">The changes, in order, each an object holding a verb (add, edit, comment, close, label-add, label-remove, link or unlink) and that verb's options under their command-line names, with the issue as issue; an add may name itself with ref so that later changes can use it as @name.</param>
/// <param name="Interpretation">The interpretation for every change that takes one and gives none of its own.</param>
/// <param name="Person">A name the person writing gives, for every change that gives none of its own.</param>
/// <param name="DryRun">Check every change and save nothing.</param>
public sealed record BatchIssueRequest(
    string FwDataPath, string ProductVersion, IReadOnlyList<System.Text.Json.Nodes.JsonNode?> Changes,
    string? Interpretation = null, string? Person = null, bool DryRun = false);
