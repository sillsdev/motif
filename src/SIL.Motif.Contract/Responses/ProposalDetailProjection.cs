using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using SIL.Motif.Contract.Model;

namespace SIL.Motif.Contract.Responses;

/// <summary>One operation inside the <c>show</c> report, with every id rendered as its text form.</summary>
/// <param name="OperationId">The operation's identity within the Proposal.</param>
/// <param name="Kind">The semantic operation kind that names the requested change.</param>
/// <param name="Target">The target entity's portable identity, when the operation has a target.</param>
/// <param name="EntityId">The portable identity of an entity created by the operation, when present.</param>
/// <param name="DependsOn">The operation identities that this operation declares as prerequisites.</param>
/// <param name="AfterJson"><c>null</c> when the operation carries no after-state at all.</param>
/// <param name="Citation">The source the operation cites, or <c>null</c> when it cites none.</param>
public sealed record ProposalOperationView(
    string OperationId,
    string Kind,
    string? Target,
    string? EntityId,
    IReadOnlyList<string> DependsOn,
    string? AfterJson,
    CitationView? Citation = null)
{
    /// <summary>The intended sequence position, or null for an operation with no relative anchor.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public OperationPlacementView? Placement { get; init; }

    /// <summary>
    /// True when the operation belongs to an Answer: the <c>analysis/answer/record</c> operation or a FieldWorks write an Answer made.
    /// Answers stay out of the intent digest, so a reader that hashes a Proposal's grammar operations leaves these out. Omitted when false.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Answer { get; init; }

    /// <summary>The composer that made this operation, from the Proposal's composer provenance; null when none recorded it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Composer { get; init; }

    /// <summary>The pending change the composer recorded for this operation; null when it recorded none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ChangeId { get; init; }

    /// <summary>The authored storage identity when it differs from the default realization.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? StorageIdOverride { get; init; }

    /// <summary>
    /// The project's current value of each field this operation changes, read from the saved project with no Trial.
    /// Present only when the read asked for current values and the operation's field could be read; null otherwise.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<CurrentFieldValue>? Current { get; init; }

    /// <summary>
    /// The entries the operation references, each with its headword and morph type as the saved project holds them now: the merged
    /// entry and the survivor of a merge. Null when the operation references no entry or the project could not be read.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<EntryLabel>? Entries { get; init; }

    /// <summary>Why <see cref="Entries"/> could not be read for a merge operation, such as an unreadable saved project; null otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EntriesUnavailable { get; init; }

    /// <summary>Projects the operation's authored intent into the shared response.</summary>
    public static ProposalOperationView From(OperationEnvelope operation) =>
        new(operation.OperationId.Value, operation.Kind, operation.Target?.Value, operation.EntityId?.Value,
            operation.DependsOn.Select(dependency => dependency.OperationId.Value).ToArray(),
            operation.After?.GetRawText(), CitationView.Of(operation))
        {
            Placement = operation.Placement is { } placement
                ? new OperationPlacementView(placement.After?.Value, placement.Before?.Value) : null,
            StorageIdOverride = operation.StorageIdOverride?.Value,
            Answer = SIL.Motif.Contract.Model.AnswerOperations.IsAnswer(operation),
        };
}

/// <summary>An entry an operation references, named so a reader can check it without a second query.</summary>
/// <param name="Id">The entry's canonical id.</param>
/// <param name="Headword">The entry's headword, or null when it has none.</param>
/// <param name="MorphType">The morph type of the entry's lexeme form, or null when it has none.</param>
/// <param name="Missing">True when the saved project holds no entry with this id (headword and morph type are then null); omitted otherwise.</param>
public sealed record EntryLabel(string Id, string? Headword, string? MorphType,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Missing = false);

/// <summary>One field an operation changes and the value the project holds for it now.</summary>
/// <param name="Target">The portable identity of the entity that holds the field.</param>
/// <param name="Field">The canonical field name, such as <c>lexical/sense/gloss</c>.</param>
/// <param name="Value">The current value as alternatives keyed by writing-system tag; empty when the field holds nothing.</param>
public sealed record CurrentFieldValue(string Target, string Field, IReadOnlyDictionary<string, string> Value);

/// <summary>The portable identities of the preceding and following neighbors of an operation.</summary>
public sealed record OperationPlacementView(string? After, string? Before);

/// <summary>The source an operation cites: a grammar section, a dictionary entry, a corpus passage.</summary>
/// <param name="Source">The work cited.</param>
/// <param name="Locator">Where in the work, such as a section or page; <c>null</c> when the whole work is cited.</param>
public sealed record CitationView(string Source, string? Locator)
{
    /// <summary>The view of an operation's citation, or <c>null</c> when it has none.</summary>
    public static CitationView? Of(SIL.Motif.Contract.Model.OperationEnvelope operation) =>
        SIL.Motif.Contract.Model.OperationCitation.FromProvenance(operation.Provenance) is { } citation
            ? new CitationView(citation.Source, citation.Locator)
            : null;

    /// <summary>The source followed by its locator, for one line of text.</summary>
    public override string ToString() => Locator is null ? Source : Source + ", " + Locator;
}

/// <summary>How many operations were added and removed between two revisions of a Proposal.</summary>
/// <param name="Added">Operations present now that the older revision lacks.</param>
/// <param name="Removed">Operations the older revision had that are gone now.</param>
/// <param name="Changed">Operations in both revisions, by id, whose content differs.</param>
public sealed record ProposalChangesSince(int Added, int Removed, int Changed);

/// <summary>
/// The builder's explanation of a Proposal: what it changes and why, in Markdown. Whoever builds the Proposal,
/// usually an agent, writes it.
/// </summary>
/// <param name="Markdown">The text.</param>
/// <param name="WrittenForIntentDigest">The Proposal content the text was written for; null before a Draft's first finalize.</param>
/// <param name="UpdatedUtc">When the text was last written.</param>
/// <param name="OutOfDate">Whether the Proposal's content changed after the text was written.</param>
/// <param name="ChangesSince">How the Proposal changed since the text was written; null when it did not.</param>
/// <param name="New">Whether the person has not looked at this text yet.</param>
public sealed record RationaleView(
    string Markdown, string? WrittenForIntentDigest, string UpdatedUtc, bool OutOfDate,
    ProposalChangesSince? ChangesSince, bool New);

/// <summary>One Comment on a Proposal, in Markdown.</summary>
/// <param name="CommentId">The Comment's number, which an edit or a delete names.</param>
/// <param name="Kind"><c>standard</c>, or <c>system</c> for a Comment Motif wrote.</param>
/// <param name="AuthorLabel">What an agent said of itself, as typed; null when the person wrote it. A label for readers only.</param>
/// <param name="PersonName">The person the Comment was written by or for; empty when unknown.</param>
/// <param name="Markdown">The text.</param>
/// <param name="WrittenForIntentDigest">The Proposal content the Comment was last written for.</param>
/// <param name="CreatedUtc">When it was added.</param>
/// <param name="EditedUtc">When a person last edited it; null when it was never edited.</param>
/// <param name="OutOfDate">Whether the Proposal's content changed after the Comment was written.</param>
/// <param name="ChangesSince">How the Proposal changed since the Comment was written; null when it did not.</param>
public sealed record CommentView(
    long CommentId, string Kind, string? AuthorLabel, string PersonName, string Markdown, string? WrittenForIntentDigest,
    string CreatedUtc, string? EditedUtc, bool OutOfDate, ProposalChangesSince? ChangesSince)
{
    /// <summary>
    /// Findings from checking the Comment against the current project. A missing value means it was not checked;
    /// an empty list means it was checked and clean; a non-empty list contains the findings.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TextFinding>? Findings { get; init; }
}

/// <summary>The <c>show</c> report: a Proposal's review state and its full operation list.</summary>
/// <param name="ProposalId">The Proposal's portable identity.</param>
/// <param name="Status">The Proposal's current lifecycle status.</param>
/// <param name="Label">The optional name shown for this Proposal.</param>
/// <param name="Rationale">What the Proposal changes and why, or <c>null</c> before one is written.</param>
/// <param name="CurrentIntentDigest">
/// <c>null</c> when the Proposal has no committed revision. A reopened Draft keeps the digest of its prior revision.
/// </param>
/// <param name="Operations">The operation views included in the report.</param>
/// <param name="SupersededBy">The replacement Proposal's identity, or <c>null</c> when there is none.</param>
/// <param name="ExtensionsJson">Optional JSON containing non-semantic extension data.</param>
/// <param name="DraftName">The name of the Draft whose operations are shown, or <c>null</c> for a committed revision.</param>
/// <param name="DraftRevision">The SHA-256 revision of the exact stored Draft JSON bytes, or <c>null</c> for a committed revision.</param>
/// <param name="Comments">The Proposal's Comments, oldest first.</param>
/// <param name="CommentsChanged">Whether the person wrote a Comment after the builder last wrote the Rationale or a Comment.</param>
/// <param name="CurrentUnavailable">Why current values were asked for and not read, such as no saved project; null otherwise.</param>
/// <param name="AppliedRecord">What Apply recorded, for an Applied Proposal that has a Receipt; null otherwise.</param>
public sealed record ProposalDetailProjection(
    string ProposalId,
    string Status,
    string? Label,
    RationaleView? Rationale,
    string? CurrentIntentDigest,
    IReadOnlyList<ProposalOperationView> Operations,
    string? SupersededBy = null,
    string? ExtensionsJson = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? DraftName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? DraftRevision = null,
    IReadOnlyList<CommentView>? Comments = null,
    bool CommentsChanged = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? CurrentUnavailable = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    AppliedRecordView? AppliedRecord = null)
{
    /// <summary>
    /// The digest of the Proposal's Answers, canonically ordered. <c>intentDigest</c> covers the Proposal's grammar operations
    /// only; Answers are excluded from it, so recording one never makes a Trial or Dry Run stale.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AnswersDigest { get; init; }

    /// <summary>The Guide sections this Proposal affects (#1282); null when not asked or not read.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GuideSectionsAffected? GuideSections { get; init; }

    /// <summary>The ambiguity patterns this Proposal reaffirms, each with who and why (#1459); null when it reaffirms none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GuideReaffirmations? Reaffirmations { get; init; }

    /// <summary>The labels on the Proposal (Backlog labels, ADR 0047); null when it has none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Labels { get; init; }

    /// <summary>The Proposal's own links (resolves, blocked-by, found-during, follow-up-of, guide, needs-decision); null when it has none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<BacklogLinkItem>? Links { get; init; }

    /// <summary>
    /// How many changes a record-file import left out of this Proposal because they were refused; null when the Proposal
    /// holds no record import. Zero means every change in the file was staged.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? RecordImportRefused { get; init; }

    /// <summary>The new records of a record import that will be made without part of their file; null when there is none. The
    /// missing fields are not kept with the Proposal.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RecordImportIncomplete? RecordImportIncomplete { get; init; }

    /// <summary>
    /// The record files of a record import, one row each, when <c>show</c> was asked to group by record; null otherwise.
    /// Then <see cref="Operations"/> is empty and <see cref="OperationTotal"/> counts the operations the rows stand for.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ProposalRecordRow>? Records { get; init; }

    /// <summary>Every row of <see cref="Records"/> after the filter, when it is one page of them; null when it is not a grouped read.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? RecordTotal { get; init; }

    /// <summary>
    /// With <c>--select intents</c> and no file, the Proposal's intents as the document <c>compose-batch --file</c> reads;
    /// null otherwise. The header carries no operations then.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public System.Text.Json.JsonElement? Intents { get; init; }

    /// <summary>With <c>--select intents</c>: <c>exact</c> when composing the intents in one batch makes the same created ids, else <c>ids-may-differ</c>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Replay { get; init; }

    /// <summary>Why <see cref="Replay"/> is <c>ids-may-differ</c>; null when it is exact.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReplayReason { get; init; }

    /// <summary>With <c>--select intents --out</c>, the file written; null otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OutReceipt? Out { get; init; }

    /// <summary>Every operation the Proposal holds, when <see cref="Operations"/> is one page of them; null when it is all of them.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? OperationTotal { get; init; }

    /// <summary>True when more operations follow this page, exactly when <see cref="NextCursor"/> is set; null on the last page and when it lists every operation.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? OperationsTruncated { get; init; }

    /// <summary>How many operations precede this page; null when <see cref="Operations"/> is not a page.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? OperationOffset { get; init; }

    /// <summary>The cursor that starts the next page of operations; null at the end or when this is not a page.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NextCursor { get; init; }

    /// <summary>The command that reads the next page with the caller's own flags; null at the end or when not set.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NextStep { get; init; }

    /// <summary>This page with the command for the next one, built from its cursor; unchanged at the end.</summary>
    public ProposalDetailProjection WithNextStep(System.Func<string, string> step) =>
        NextCursor is { } next ? this with { NextStep = step(next) } : this;

    /// <summary>Every operation, with <see cref="OperationTotal"/> set so a reader can check the list against the count.</summary>
    public ProposalDetailProjection WithTotal() =>
        Records is null ? this with { OperationTotal = Operations.Count } : this with { RecordTotal = Records.Count };

    /// <summary>The size over which a page leaves <see cref="ExtensionsJson"/> out and says how many bytes it holds.</summary>
    public const int ExtensionsPageBytes = 1024;

    /// <summary>
    /// How many bytes of <see cref="ExtensionsJson"/> this page left out because they would not fit beside the rows; null when
    /// the page carries them whole. <c>show --select intents --out</c> writes the composing intents they came from.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ExtensionsOmittedBytes { get; init; }

    /// <summary>One page of the operations, with the total and the offset that starts the next page.</summary>
    public ProposalDetailProjection Window(int offset, int limit)
    {
        if (Records is not null)
        {
            var rows = ResultPaging.Window(Records, offset, limit);
            return this with
            {
                Records = rows, RecordTotal = Records.Count, OperationOffset = offset,
                NextCursor = ResultPaging.NextCursor(offset, rows.Count, Records.Count),
            };
        }
        var page = ResultPaging.Window(Operations, offset, limit);
        var extensionBytes = ExtensionsJson is null ? 0 : System.Text.Encoding.UTF8.GetByteCount(ExtensionsJson);
        var omit = extensionBytes > ExtensionsPageBytes;
        return this with
        {
            ExtensionsJson = omit ? null : ExtensionsJson,
            ExtensionsOmittedBytes = omit ? extensionBytes : null,
            Operations = page, OperationTotal = Operations.Count, OperationOffset = offset,
            OperationsTruncated = offset + page.Count < Operations.Count ? true : null,
            NextCursor = ResultPaging.NextCursor(offset, page.Count, Operations.Count),
        };
    }
}

/// <summary>The file an <c>--out</c> wrote: the intents of <c>show --select intents</c>, or the whole answer of a capped read.</summary>
/// <param name="Path">The full path written.</param>
/// <param name="Format">The file's format, <c>json</c>.</param>
/// <param name="Rows">How many rows the file holds.</param>
/// <param name="Sha256"><c>sha256:</c> and the hex of the file's bytes.</param>
public sealed record OutReceipt(string Path, string Format, int Rows, string Sha256);
