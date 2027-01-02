using System.Linq;
namespace SIL.Motif.Contract.Responses;

/// <summary>Where a Proposal stands for the person deciding what to look at next.</summary>
public enum ProposalGroup
{
    /// <summary>A complete Trial matches the project and the Proposal as they are now.</summary>
    WaitingForYou,

    /// <summary>The Proposal, or the project, moved since the Trial, or the Trial is running or did not finish.</summary>
    NeedsAnotherTry,

    /// <summary>The Proposal has never been tried.</summary>
    NotTried,

    /// <summary>The person's own collected changes, which no FieldWorks save has applied yet.</summary>
    NotAppliedYet,

    /// <summary>Closed: applied, rejected, superseded or withdrawn.</summary>
    SetAside,
}

/// <summary>One approved word a Trial would stop parsing.</summary>
/// <param name="Word">The word's spelling.</param>
/// <remarks>A per-word reason field will follow (#259); the list shape is fixed now so adding it changes nothing else.</remarks>
public sealed record LostApprovedWord(string Word);

/// <summary>How many operations of one kind a Proposal carries, in the words a person reads.</summary>
/// <param name="Kind">The kind's stable key, such as <c>rule</c> or <c>parse-approved</c>.</param>
/// <param name="Count">How many changes of this kind the Proposal holds.</param>
/// <param name="Text">The count and its noun in the right number, such as "3 parses approved".</param>
public sealed record ChangeKindCount(string Kind, int Count, string Text);

/// <summary>The numbers a Proposal's latest Trial measured, each beside today's.</summary>
/// <param name="JobId">The Trial's durable job id.</param>
/// <param name="CompletedUtc">When the Trial finished, or null while it runs.</param>
/// <param name="Freshness">Whether the Trial still matches the project and the Proposal.</param>
/// <param name="WordScope">Which words the Trial parsed: the chosen words, the Default Selection or every word.</param>
/// <param name="TextCoveragePercent">The share of Selection words that parse.</param>
/// <param name="ApprovedKept">Approved words whose analysis the parser still builds.</param>
/// <param name="ApprovedTotal">Words with an approved analysis.</param>
/// <param name="WordTimeMs">Parse time spent on words, in milliseconds.</param>
/// <param name="WarningCount">Grammar findings at any level.</param>
/// <param name="LostApproved">Words whose approved analysis the Trial no longer builds.</param>
/// <param name="NoLongerFits">Changes that no longer fit the project.</param>
public sealed record TrialSummary(
    string JobId,
    DateTimeOffset? CompletedUtc,
    TrialFreshness Freshness,
    TrialWordScope WordScope,
    Paired<double?> TextCoveragePercent,
    Paired<int> ApprovedKept,
    Paired<int> ApprovedTotal,
    [property: System.Text.Json.Serialization.JsonIgnore] Paired<double?> WordTimeMs,
    Paired<int?> WarningCount,
    int LostApproved,
    int NoLongerFits)
{
    /// <summary>Whether the Trial's losses could be compared against complete correctness evidence.</summary>
    public bool LostApprovedKnown { get; init; }

    /// <summary>The most lost words a summary names; <see cref="LostApproved"/> still counts every one.</summary>
    public const int MostLostWordsNamed = 50;

    /// <summary>
    /// The words whose approved analysis the Trial no longer builds, taken from
    /// <c>ReviewNumbersResponse.WordsLosingApprovedAnalysis</c> (the comparison of the earlier and Trial correctness
    /// Assessments), in the Trial's word order, up to
    /// <see cref="MostLostWordsNamed"/>. Its length is <see cref="LostApproved"/> unless that is larger.
    /// </summary>
    public IReadOnlyList<LostApprovedWord> LostApprovedWords { get; init; } = [];

    /// <summary>Parser work measured for this Trial against its Baseline, when available.</summary>
    public TrialWork? Work { get; init; }
}

/// <summary>One Proposal as the Proposals page and <c>motif proposals</c> list it.</summary>
/// <param name="ProposalId">The Proposal's canonical id.</param>
/// <param name="Label">What the Proposal is called.</param>
/// <param name="Status">The stored workflow status.</param>
/// <param name="Group">Where the Proposal stands.</param>
/// <param name="IsPendingDraft">Whether this is the person's own pending changes.</param>
/// <param name="ChangeKinds">What the Proposal changes, counted by kind.</param>
/// <param name="Standing">Whether the latest Trial still describes the Proposal; not tried when there is none.</param>
/// <param name="Trial">The latest Trial's numbers, or null when none was ever tried.</param>
/// <param name="AlsoChangedBy">The ids of other Proposals that change one of the same words.</param>
public sealed record ProposalCard(
    string ProposalId,
    string Label,
    string Status,
    ProposalGroup Group,
    bool IsPendingDraft,
    IReadOnlyList<ChangeKindCount> ChangeKinds,
    TrialStanding Standing,
    TrialSummary? Trial,
    IReadOnlyList<string> AlsoChangedBy)
{
    /// <summary>Whether the Proposal is a Draft that is not finalized yet.</summary>
    public bool IsDraft { get; init; }

    /// <summary>Whether the Proposal has a Rationale.</summary>
    public bool HasRationale { get; init; }

    /// <summary>Whether the person has not looked at the Rationale yet.</summary>
    public bool RationaleNew { get; init; }

    /// <summary>Whether the person left a note.</summary>
    public bool HasNote { get; init; }

    /// <summary>Whether the Proposal has not yet been viewed on the Proposals page.</summary>
    public bool IsUnread { get; init; }

    /// <summary>The builder recorded in the Proposal's non-semantic metadata, if supplied.</summary>
    public string? Builder { get; init; }

    /// <summary>The model recorded in the Proposal's non-semantic metadata, if supplied.</summary>
    public string? Model { get; init; }

    /// <summary>The question recorded in the Proposal's non-semantic metadata, if supplied.</summary>
    public string? Question { get; init; }

    /// <summary>The earliest recorded revision time, if the Proposal has been finalized.</summary>
    public DateTimeOffset? FirstFinalizedUtc { get; init; }
    /// <summary>
    /// For an applied Proposal read with <c>--applied</c> or <c>--composer</c>: the composers that made its changes and the
    /// objects each changed (only the named composer's when one was asked for); null otherwise.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AppliedComposerView>? AppliedComposers { get; init; }

    /// <summary>The labels on the Proposal, kept in the store beside the project; null when it has none.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Labels { get; init; }

    /// <summary>The Proposal's own links; null when it has none.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<IssueLinkItem>? Links { get; init; }

    /// <summary>The id of the Request this Proposal answers, or null.</summary>
    public string? RequestId { get; init; }
}

/// <summary>A stored Proposal or Draft whose content cannot be read, so it has no card.</summary>
/// <param name="ProposalId">The Proposal's canonical id.</param>
/// <param name="Label">What the Proposal is called, or its id when it has no label.</param>
/// <param name="Reason">Why the content could not be read, in one line.</param>
/// <param name="DraftName">The Draft's name, or null when the content is not held as a Draft.</param>
public sealed record UnreadableProposal(string ProposalId, string Label, string Reason, string? DraftName = null);

/// <summary>Every Proposal in the project, grouped by what the person should do with it.</summary>
/// <param name="Proposals">The listed Proposals, grouped in display order.</param>
/// <param name="SetAsideCount">How many closed (applied, rejected, superseded, withdrawn) Proposals exist.</param>
public sealed record ProposalStandings(IReadOnlyList<ProposalCard> Proposals, int SetAsideCount)
{
    /// <summary>
    /// Stored Proposals and Drafts discovered unreadable while reading. They stay in the store untouched and are left
    /// out of <see cref="Proposals"/>. When set-aside rows are not read, <see cref="SetAsideCount"/> counts their
    /// header rows directly.
    /// </summary>
    public IReadOnlyList<UnreadableProposal> Unreadable { get; init; } = [];

    /// <summary>How many Proposals matched in all when this is a page of them; null when it is not a page.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? Total { get; init; }

    /// <summary>How many stored items could not be read when <see cref="Unreadable"/> lists only the first of them; null otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? UnreadableTotal { get; init; }

    /// <summary>How many Proposals this page skipped; null when it is not a page.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? Offset { get; init; }

    /// <summary>The cursor that starts the next page; null at the end or when this is not a page.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? NextCursor { get; init; }

    /// <summary>The command that reads the next page with the caller's own flags; null at the end or when not set.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? NextStep { get; init; }

    /// <summary>The file holding the whole answer, when <c>--out</c> asked for one.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public OutReceipt? Out { get; init; }

    /// <summary>This page with the command for the next one, built from its cursor; unchanged at the end.</summary>
    public ProposalStandings WithNextStep(System.Func<string, string> step) =>
        NextCursor is { } next ? this with { NextStep = step(next) } : this;

    /// <summary>One page of the Proposals, with the total and the offset that starts the next page.</summary>
    public ProposalStandings Window(int offset, int limit)
    {
        IReadOnlyList<ProposalCard> page;
        int total;
        string? nextCursor;
        if (Proposals is IDeferredRows<ProposalCard> deferred)
        {
            page = deferred.Slice(offset, limit, out var nextOffset, out total);
            nextCursor = nextOffset < total ? ResultPaging.Cursor(nextOffset) : null;
        }
        else
        {
            page = ResultPaging.Window(Proposals, offset, limit);
            total = Proposals.Count;
            nextCursor = ResultPaging.NextCursor(offset, page.Count, total);
        }
        return this with
        {
            Proposals = page, Total = total, Offset = offset,
            Unreadable = Unreadable.Count > ResultPaging.DefaultLimit ? [.. Unreadable.Take(ResultPaging.DefaultLimit)] : Unreadable,
            UnreadableTotal = Unreadable.Count > ResultPaging.DefaultLimit ? Unreadable.Count : null,
            NextCursor = nextCursor,
        };
    }
}
