namespace SIL.Motif.Contract.Responses;

/// <summary>A target word a Backlog item names.</summary>
/// <param name="Form">The word form.</param>
/// <param name="Effect"><c>gain</c>, <c>change</c> or <c>lose</c>, or null.</param>
public sealed record BacklogWordItem(string Form, string? Effect);

/// <summary>A link on a Backlog item.</summary>
/// <param name="Kind"><c>blocked-by</c>, <c>found-during</c>, <c>follow-up-of</c>, <c>resolves</c>, <c>guide</c> or <c>needs-decision</c>.</param>
/// <param name="Ref">A <c>BI-n</c>, an external reference such as <c>pangloss#891</c>, a Proposal id, a section number, or for a needs-decision link the role.</param>
/// <param name="External">Whether the reference is text Motif does not resolve.</param>
/// <param name="Text">For a needs-decision link, the question.</param>
/// <param name="Cleared">Whether the link no longer holds: a decision answered, or a blocker closed.</param>
/// <param name="Answer">For a cleared needs-decision link, the recorded answer.</param>
public sealed record BacklogLinkItem(string Kind, string Ref, bool External, string? Text, bool Cleared, string? Answer);

/// <summary>How many of an item's children are in each state.</summary>
/// <param name="Total">All children, at any depth below the item that are leaves, or the item's direct children when it has no deeper ones.</param>
/// <param name="Done">Children closed as Done.</param>
/// <param name="Answered">Children closed as Answered.</param>
/// <param name="Dropped">Children closed as Dropped.</param>
/// <param name="Open">Children still open.</param>
/// <param name="Blocked">Open children with an open blocker.</param>
/// <param name="Text">The roll-up in words, such as <c>3 of 20 done, 1 blocked</c>.</param>
public sealed record BacklogRollup(int Total, int Done, int Answered, int Dropped, int Open, int Blocked, string Text);

/// <summary>A Draft or Proposal that resolves an item, as the item shows it.</summary>
/// <param name="Id">The Proposal's canonical id.</param>
/// <param name="Name">The Draft's name while it is a Draft, or null.</param>
/// <param name="Label">What the Proposal is called, or null before it has one.</param>
/// <param name="State"><c>draft</c>, <c>proposal</c>, <c>applied</c> or <c>discarded</c> (rejected, withdrawn or superseded).</param>
/// <param name="Status">The stored status, such as <c>proposed</c>, <c>deferred</c> or <c>rejected</c>.</param>
/// <param name="Trial">
/// Where the latest Trial stands, as <c>proposals</c> shows it; for an applied Proposal, where it stood when applied,
/// and null when the Receipt did not keep it.
/// </param>
/// <param name="TrialJobId">The latest Trial's job id, or null when none was tried.</param>
/// <param name="TrialCompletedUtc">When the latest Trial finished, or null.</param>
/// <param name="AppliedBy">For an applied Proposal, who applied it, read from its Receipt; null when none was kept.</param>
/// <param name="AppliedUtc">For an applied Proposal, when it was applied.</param>
/// <param name="AppliedMode">For an applied Proposal, its mode: <c>person</c>, <c>autonomous</c> or <c>unknown</c>.</param>
/// <param name="TrialGate">For an applied Proposal, its Trial report's gate at Apply, or null.</param>
public sealed record BacklogProposalItem(
    string Id, string? Name, string? Label, string State, string Status, TrialStanding? Trial, string? TrialJobId,
    DateTimeOffset? TrialCompletedUtc, string? AppliedBy, string? AppliedUtc, string? AppliedMode, string? TrialGate)
{
    /// <summary>Whether the Trial fields above came from the Proposal's Receipt at Apply rather than a live Trial job.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool TrialFromReceipt { get; init; }
}

/// <summary>One Backlog item as a front end shows it, with its state read from its linked Proposals.</summary>
/// <param name="Id">The permanent id, <c>BI-n</c>; never reused.</param>
/// <param name="Title">The title.</param>
/// <param name="Intent">The intent in words, or null.</param>
/// <param name="Scope">The scope, such as a slot or class, or null.</param>
/// <param name="WordSet">A saved word set id, or null.</param>
/// <param name="Words">Target words with their effects.</param>
/// <param name="Effect">The effect the change should have on the target words.</param>
/// <param name="Rung">The mechanism-ladder rung planned, or null.</param>
/// <param name="RungTried">Rungs already tried.</param>
/// <param name="Cites">Free-text citations.</param>
/// <param name="Question">Whether the item is a question to answer rather than a change to make.</param>
/// <param name="Parent">The parent item, or null.</param>
/// <param name="Position">The item's place among its siblings, from 1.</param>
/// <param name="Labels">The labels.</param>
/// <param name="Status"><c>open</c> or <c>closed</c>.</param>
/// <param name="Stage">While open, <c>draft</c> or <c>proposed</c> when a linked Draft or Proposal says so, else null.</param>
/// <param name="Outcome">When closed, <c>done</c>, <c>answered</c> or <c>dropped</c>.</param>
/// <param name="Blocked">Whether an open blocked-by link holds the item.</param>
/// <param name="Answer">The answer, for an answered item.</param>
/// <param name="DropReason">The reason, for a dropped item.</param>
/// <param name="ClosedGuide">The Guide section an answer cites.</param>
/// <param name="SupersededBy">The item that replaces a dropped item.</param>
/// <param name="MergedInto">The item a dropped item was merged into.</param>
/// <param name="Links">Every link, including cleared ones.</param>
/// <param name="Children">The ids of the direct children in order.</param>
/// <param name="Rollup">The children's roll-up, or null when the item has none.</param>
/// <param name="CreatedBy">Who created it, as the call log names the caller.</param>
/// <param name="CreatedSession">The session that created it, or null.</param>
/// <param name="CreatedUtc">When it was created.</param>
/// <param name="UpdatedBy">Who last changed it.</param>
/// <param name="UpdatedUtc">When it was last changed.</param>
public sealed record BacklogItemView(
    string Id, string Title, string? Intent, string? Scope, string? WordSet, IReadOnlyList<BacklogWordItem> Words, string? Effect,
    int? Rung, IReadOnlyList<int> RungTried, IReadOnlyList<string> Cites, bool Question, string? Parent, int Position,
    IReadOnlyList<string> Labels, string Status, string? Stage, string? Outcome, bool Blocked, string? Answer, string? DropReason,
    string? ClosedGuide, string? SupersededBy, string? MergedInto, IReadOnlyList<BacklogLinkItem> Links,
    IReadOnlyList<string> Children, BacklogRollup? Rollup, string CreatedBy, string? CreatedSession, string CreatedUtc,
    string UpdatedBy, string UpdatedUtc)
{
    /// <summary>
    /// The Drafts and Proposals that resolve the item, each with its state, latest Trial and, once applied, who applied it and when.
    /// <c>backlog show</c> and <c>backlog list</c> set it (empty when none links); the verbs that change an item leave it null.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<BacklogProposalItem>? Proposals { get; init; }
}

/// <summary>The answer of every Backlog verb that returns one item.</summary>
/// <param name="Item">The item as it stands now.</param>
/// <param name="Note">What changed, in a sentence, or null.</param>
public sealed record BacklogItemResponse(BacklogItemView Item, string? Note = null);

/// <summary>Counts of matching Backlog items in one group.</summary>
/// <param name="Group">The matching label, <c>multiple</c> when an item carries more than one matching label, or <c>none</c> when it carries none.</param>
/// <param name="Total">How many matching items are in this group.</param>
/// <param name="Open">How many of them are open.</param>
/// <param name="Blocked">How many open items in this group are blocked.</param>
/// <param name="Closed">How many of them are closed.</param>
public sealed record BacklogGroupCount(string Group, int Total, int Open, int Blocked, int Closed);

/// <summary>A page of Backlog items.</summary>
/// <param name="Items">The items on this page, in id order.</param>
/// <param name="Total">How many items match.</param>
/// <param name="NextCursor">The cursor of the next page, or null.</param>
public sealed record BacklogListResponse(IReadOnlyList<BacklogItemView> Items, int Total, string? NextCursor)
{
    /// <summary>How many matching items are open across all pages.</summary>
    public int OpenTotal { get; init; }

    /// <summary>How many matching open items are blocked across all pages.</summary>
    public int BlockedTotal { get; init; }

    /// <summary>The label prefix requested with <c>--group-by</c>, or null.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? GroupBy { get; init; }

    /// <summary>Counts per group in order when <c>--group-by</c> was requested, including <c>multiple</c> and <c>none</c>.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<BacklogGroupCount>? Groups { get; init; }

    /// <summary>How many groups were omitted so the response stays within the read budget.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int GroupsOmitted { get; init; }
}

/// <summary>A defined label.</summary>
/// <param name="Name">The label.</param>
/// <param name="Description">What it means.</param>
/// <param name="Items">How many items carry it.</param>
/// <param name="Proposals">How many Drafts and Proposals carry it.</param>
public sealed record BacklogLabelItem(string Name, string Description, int Items, int Proposals = 0);

/// <summary>The labels of a project's Backlog.</summary>
/// <param name="Labels">Every defined label.</param>
public sealed record BacklogLabelsResponse(IReadOnlyList<BacklogLabelItem> Labels);

/// <summary>What an export wrote.</summary>
/// <param name="Path">The file written, or null when the lines are returned.</param>
/// <param name="Labels">Label lines.</param>
/// <param name="Items">Item lines.</param>
/// <param name="Text">The JSONL text, when no file was named.</param>
public sealed record BacklogExportResponse(string? Path, int Labels, int Items, string? Text);

/// <summary>What an import did.</summary>
/// <param name="Labels">Labels added or updated.</param>
/// <param name="Imported">Items added with their ids kept.</param>
/// <param name="Unchanged">Items already held with the same content.</param>
public sealed record BacklogImportResponse(int Labels, int Imported, int Unchanged);
