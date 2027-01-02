namespace SIL.Motif.Contract.Responses;

/// <summary>A target word an issue names.</summary>
/// <param name="Form">The word form.</param>
/// <param name="Effect"><c>gain</c>, <c>change</c> or <c>lose</c>, or null.</param>
public sealed record IssueWordItem(string Form, string? Effect);

/// <summary>A link on an issue.</summary>
/// <param name="Kind"><c>blocked-by</c>, <c>found-during</c>, <c>follow-up-of</c>, <c>resolves</c>, <c>guide</c> or <c>needs-decision</c>.</param>
/// <param name="Ref">A <c>BI-n</c>, an external reference such as <c>pangloss#891</c>, a Proposal id, a section number, or for a needs-decision link the role.</param>
/// <param name="External">Whether the reference is text Motif does not resolve. Motif does not check outside references automatically.</param>
/// <param name="Text">For a needs-decision link, the question.</param>
/// <param name="Cleared">Whether the link no longer holds: a decision answered, or an issue blocker closed. Outside blockers are never checked or cleared automatically and must be unlinked.</param>
/// <param name="Answer">For a cleared needs-decision link, the recorded answer.</param>
public sealed record IssueLinkItem(string Kind, string Ref, bool External, string? Text, bool Cleared, string? Answer)
{
    /// <summary>Whether the reference names an issue the project does not hold.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool NotInProject { get; init; }
}

/// <summary>How many of an item's children are in each state.</summary>
/// <param name="Total">All children, at any depth below the item that are leaves, or the item's direct children when it has no deeper ones.</param>
/// <param name="Done">Children closed as Done.</param>
/// <param name="Answered">Children closed as Answered.</param>
/// <param name="Dropped">Children closed as Dropped.</param>
/// <param name="Open">Children still open.</param>
/// <param name="Blocked">Open children with an open blocker.</param>
/// <param name="Text">The roll-up in words, such as <c>3 of 20 done, 1 blocked</c>.</param>
public sealed record IssueRollup(int Total, int Done, int Answered, int Dropped, int Open, int Blocked, string Text);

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
public sealed record IssueProposalItem(
    string Id, string? Name, string? Label, string State, string Status, TrialStanding? Trial, string? TrialJobId,
    DateTimeOffset? TrialCompletedUtc, string? AppliedBy, string? AppliedUtc, string? AppliedMode, string? TrialGate)
{
    /// <summary>Whether the Trial fields above came from the Proposal's Receipt at Apply rather than a live Trial job.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool TrialFromReceipt { get; init; }

    /// <summary>What <c>--force</c> went past at Apply; absent when the Apply was not forced.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AppliedForce? Forced { get; init; }
}

/// <summary>One issue as a front end shows it, with its state read from its linked Proposals.</summary>
/// <param name="Id">The permanent id, <c>BI-n</c>; never reused.</param>
/// <param name="Title">The title.</param>
/// <param name="Intent">The description of the issue as FieldWorks Markdown, or null.</param>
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
/// <param name="Number">The number in <paramref name="Id"/>, or null when the stored number is not digits.</param>
/// <param name="RecordId">The Notebook record's guid, which is the issue's permanent identity.</param>
/// <param name="ClosingNote">For a closed issue, the note written when it closed, as FieldWorks Markdown; null when it has none.</param>
/// <param name="FiledBy"><c>finalize</c> when <c>finalize</c> filed it to track a Proposal, else null; a site may leave these out.</param>
/// <param name="Comments">The dated comments and interpretations written on it, oldest first.</param>
/// <param name="Findings">What the read found wrong in this record, such as a duplicate number or a parent loop; empty when nothing.</param>
public sealed record IssueView(
    string Id, string Title, string? Intent, string? Scope, string? WordSet, IReadOnlyList<IssueWordItem> Words, string? Effect,
    int? Rung, IReadOnlyList<int> RungTried, IReadOnlyList<string> Cites, bool Question, string? Parent, int Position,
    IReadOnlyList<string> Labels, string Status, string? Stage, string? Outcome, bool Blocked, string? Answer, string? DropReason,
    string? ClosedGuide, string? SupersededBy, string? MergedInto, IReadOnlyList<IssueLinkItem> Links,
    IReadOnlyList<string> Children, IssueRollup? Rollup, string CreatedBy, string? CreatedSession, string CreatedUtc,
    string UpdatedBy, string UpdatedUtc, int? Number, string RecordId, string? ClosingNote, string? FiledBy,
    IReadOnlyList<string> Comments, IReadOnlyList<IssueFindingItem> Findings)
{
    /// <summary>
    /// The Drafts and Proposals that resolve the item, each with its state, latest Trial and, once applied, who applied it and when.
    /// <c>issue show</c> and <c>issue list</c> set it (empty when none links); the verbs that change an item leave it null.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<IssueProposalItem>? Proposals { get; init; }

    /// <summary>The running words the change affects; null when the issue has no size, which is not zero.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)]
    public long? Size { get; init; }

    /// <summary><c>hand</c> when the size was given, <c>counted</c> when Motif counted it, or <c>label</c> when read from a <c>size:&lt;n&gt;</c> label; null when there is no size.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? SizeFrom { get; init; }

    /// <summary>The corpus a counted size was counted in: the project's Sources by id, or a saved Selection by name.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? SizeCorpus { get; init; }
}

/// <summary>Something wrong in the stored issue records; reading never repairs it.</summary>
/// <param name="Kind">Such as <c>duplicate-number</c>, <c>parent-loop</c> or <c>text-unwritable</c>.</param>
/// <param name="Records">The record guids involved.</param>
/// <param name="Message">A sentence naming the records and how they are shown.</param>
public sealed record IssueFindingItem(string Kind, IReadOnlyList<string> Records, string Message);

/// <summary>The answer of every issue verb that returns one item.</summary>
/// <param name="Item">The item as it stands now.</param>
/// <param name="Note">What changed, in a sentence, or null.</param>
public sealed record IssueResponse(IssueView Item, string? Note = null);

/// <summary>Counts of matching issues in one group.</summary>
/// <param name="Group">The matching label, <c>multiple</c> when an item carries more than one matching label, or <c>none</c> when it carries none.</param>
/// <param name="Total">How many matching items are in this group.</param>
/// <param name="Open">How many of them are open.</param>
/// <param name="Blocked">How many open items in this group are blocked.</param>
/// <param name="Closed">How many of them are closed.</param>
public sealed record IssueGroupCount(string Group, int Total, int Open, int Blocked, int Closed);

/// <summary>A page of issues.</summary>
/// <param name="Items">The items on this page, in id order.</param>
/// <param name="Total">How many issues match.</param>
/// <param name="NextCursor">The cursor of the next page, or null.</param>
public sealed record IssueListResponse(IReadOnlyList<IssueView> Items, int Total, string? NextCursor)
{
    /// <summary>Up to five findings on the stored records; null when there are none.</summary>
    public IReadOnlyList<string>? Warnings { get; init; }

    /// <summary>How many matching issues are open across all pages.</summary>
    public int OpenTotal { get; init; }

    /// <summary>How many matching open issues are blocked across all pages.</summary>
    public int BlockedTotal { get; init; }

    /// <summary>The label prefix requested with <c>--group-by</c>, or null.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? GroupBy { get; init; }

    /// <summary>Counts per group in order when <c>--group-by</c> was requested, including <c>multiple</c> and <c>none</c>.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<IssueGroupCount>? Groups { get; init; }

    /// <summary>How many groups were omitted so the response stays within the read budget.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int GroupsOmitted { get; init; }
}
