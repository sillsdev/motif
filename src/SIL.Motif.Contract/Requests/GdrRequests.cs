using SIL.Motif.Contract.Baselines;

namespace SIL.Motif.Contract.Requests;

/// <summary>Lists the Grammar Guide in the current Baseline.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="ExpectedBaseline">The required Baseline identity; null accepts the current Baseline.</param>
/// <param name="Limit">The most sections one page holds, 1 to 200; with none, as many as fit the read budget.</param>
/// <param name="Cursor">The nextCursor of the page before.</param>
/// <param name="Out">A file to write every section to, or the page when limit or cursor is given; the answer carries its receipt.</param>
/// <param name="Force">Whether out may replace an existing file.</param>
/// <param name="NextStep">Builds the command that reads the page after this one from its cursor; the page is cut to fit the budget with that command in it.</param>
public sealed record GdrListRequest(string ProjectPath, BaselineToken? ExpectedBaseline = null, int? Limit = null, string? Cursor = null,
    string? Out = null, bool Force = false, [property: System.Text.Json.Serialization.JsonIgnore] Func<string, string>? NextStep = null);

/// <summary>Reads one Grammar Guide section's Discussion from the current Baseline.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Id">The record's section number or its canonical id.</param>
/// <param name="ExpectedBaseline">The required Baseline identity; null accepts the current Baseline.</param>
/// <param name="AsOf">A Draft name or Proposal id whose edits of this section are shown as if applied; null shows the Baseline.</param>
/// <param name="Limit">The most Discussion paragraphs one page holds, 1 to 200; with none, as many as fit the read budget.</param>
/// <param name="Cursor">The nextCursor of the page before.</param>
/// <param name="Out">A file to write every paragraph to, or the page when limit or cursor is given; the answer carries its receipt.</param>
/// <param name="Force">Whether out may replace an existing file.</param>
/// <param name="NextStep">Builds the command that reads the page after this one from its cursor; the page is cut to fit the budget with that command in it.</param>
public sealed record GdrShowRequest(string ProjectPath, string Id, BaselineToken? ExpectedBaseline = null, string? AsOf = null,
    int? Limit = null, string? Cursor = null, string? Out = null, bool Force = false,
    [property: System.Text.Json.Serialization.JsonIgnore] Func<string, string>? NextStep = null);

/// <summary>Stages an edit of one Grammar Guide section, given as FieldWorks Markdown, in a Draft.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Id">The record's section number or its canonical id.</param>
/// <param name="Markdown">The whole record as <c>guide show --format fw-md</c> prints it, or the Discussion body alone.</param>
/// <param name="Draft">The name of an existing Draft to stage into; null stages into the pending changes.</param>
public sealed record GdrEditRequest(string ProjectPath, string Id, string Markdown, string? Draft = null);

/// <summary>One section edit of a batch, with the line of the JSONL file it came from.</summary>
/// <param name="Row">The one-based line of the JSONL file, so refusals name the line to fix.</param>
/// <param name="Section">The Grammar Guide section, such as <c>GDR-4</c> or its canonical id.</param>
/// <param name="Markdown">The whole record or Discussion body Markdown; empty when <paramref name="ReadError"/> is set.</param>
/// <param name="SourcePath">The file path when read from a <c>file</c> entry, or null for inline <c>text</c>.</param>
/// <param name="ReadError">A read or confinement error for this row's <c>file</c>, or null when read cleanly.</param>
public sealed record GdrEditBatchRowInput(int Row, string Section, string Markdown, string? SourcePath = null, string? ReadError = null);

/// <summary>
/// Stages many Grammar Guide section edits together in a single project load and Draft save.
/// </summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Rows">The section edits in file order.</param>
/// <param name="Draft">The name of an existing Draft to stage into; null stages into the pending changes.</param>
public sealed record GdrEditBatchRequest(string ProjectPath, IReadOnlyList<GdrEditBatchRowInput> Rows, string? Draft = null);

/// <summary>Stages a new Grammar Guide section or part, with an optional body, in a Draft (ADR 0005).</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Title">The new item's title, plain text.</param>
/// <param name="Parent">The section number or canonical id of the part or section it goes under; null for the top of the list.</param>
/// <param name="After">The section number or canonical id of the sibling it follows; null puts it last under its parent.</param>
/// <param name="Markdown">The Discussion as FieldWorks Markdown, or null for an empty body.</param>
/// <param name="WritingSystem">The title's writing system tag; null uses the project's default analysis writing system.</param>
/// <param name="Draft">The name of an existing Draft to stage into; null stages into the pending changes.</param>
public sealed record GdrAddRequest(string ProjectPath, string Title, string? Parent = null, string? After = null,
    string? Markdown = null, string? WritingSystem = null, string? Draft = null);

/// <summary>Moves a Grammar Guide section, with its subtree, under another parent or to another place among its siblings.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Id">The section number or its canonical id; its number and id do not change.</param>
/// <param name="Parent">The section number or canonical id of the new parent; null puts the section at the top of the list.</param>
/// <param name="After">The section number or canonical id of the new sibling it follows; null puts it last (or first with <paramref name="Before"/>).</param>
/// <param name="Before">The section number or canonical id of the new sibling it precedes; not given together with <paramref name="After"/>.</param>
/// <param name="Draft">The name of an existing Draft to stage into; null stages into the pending changes.</param>
public sealed record GdrMoveRequest(string ProjectPath, string Id, string? Parent = null, string? After = null,
    string? Before = null, string? Draft = null);

/// <summary>Stages one judgement call, "A or B, I am choosing A, because ...", under a section's Decisions heading.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Id">The record's section number or its canonical id.</param>
/// <param name="Choosing">The option taken.</param>
/// <param name="Over">The option not taken.</param>
/// <param name="Because">The reason, in one line.</param>
/// <param name="Draft">The name of an existing Draft to stage into; null stages into the pending changes.</param>
public sealed record GdrDecideRequest(string ProjectPath, string Id, string Choosing, string Over, string Because, string? Draft = null);

/// <summary>One judgement call of a batch, with the line of the file it came from.</summary>
/// <param name="Row">The one-based line of the JSONL file, so a refusal names the line to fix.</param>
/// <param name="Section">The Grammar Guide section, such as <c>GDR-4</c> or its canonical id.</param>
/// <param name="Choosing">The option chosen, in one line of inline Markdown.</param>
/// <param name="Over">The option set aside, in one line of inline Markdown.</param>
/// <param name="Because">The reason, in one line of inline Markdown.</param>
public sealed record GdrDecisionRow(int Row, string Section, string Choosing, string Over, string Because);

/// <summary>
/// Stages many judgement calls in one command. Every row is read as the Guide will read it before anything is staged, so a
/// bad row fails the whole batch and stages nothing.
/// </summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Rows">The decisions in file order; rows for one section are added to its Decisions list in that order.</param>
/// <param name="Draft">The name of an existing Draft to stage into; null stages into the pending changes.</param>
/// <param name="DryRun">Whether to report each row's result without staging.</param>
public sealed record GdrDecideBatchRequest(string ProjectPath, IReadOnlyList<GdrDecisionRow> Rows, string? Draft = null, bool DryRun = false);

/// <summary>Finds the object at a project path in the current Baseline, for a link to it.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Path">The FieldWorks Markdown project path, such as <c>/lexicon/entry-1</c>.</param>
/// <param name="ExpectedBaseline">The required Baseline identity, such as the one the linking record was read from; null accepts the current Baseline.</param>
public sealed record GdrLinkToPathRequest(string ProjectPath, string Path, BaselineToken? ExpectedBaseline = null);

/// <summary>
/// Checks that the Grammar Guide are in sync with the grammar in the current Baseline (ADR 0005): every rule and
/// affix process has a section, no section cites a deleted object, and every example still parses as its section says
/// by the latest Trial or Assessment rows already stored.
/// </summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="ExpectedBaseline">The required Baseline identity; null accepts the current Baseline.</param>
/// <param name="RunBlocks">Whether to run the Guide's <c>motif-query</c> blocks read-only; false lists them as skipped.</param>
/// <param name="BlockTimeoutSeconds">The longest one block may run before it is reported as failed.</param>
/// <param name="BuildIndex">Whether to build the corpus parse index a block needs when it is missing or stale (once per distinct shape); the timeout then bounds the query, not the build.</param>
/// <param name="Claims">Whether to check the Guide's <c>motif-claim</c> blocks and sort each claim's words into fits, fits unverified, does not fit, unknown predicted and unknown.</param>
/// <param name="Approved">A JSONL file of approved readings (the <c>--approved</c> file of <c>query words</c>) that settles which words fit; without it the approved analyses the project already holds settle it.</param>
/// <param name="At"><c>baseline</c> or a Proposal id: check the Guide (and claims, with <paramref name="Claims"/>) against the stored Baseline copy, or the Guide and grammar after that Proposal (its latest Trial copy while current, else a scratch build); null reads the current Baseline and each block's own grammar.</param>
/// <param name="Limit">With <c>claims</c>: the most Guide sections one page holds, 1 to 200; with none, as many as fit the read budget. A page carries the sections' claims and query blocks.</param>
/// <param name="Cursor">With <c>claims</c>: the nextCursor of the page before.</param>
/// <param name="Out">With <c>claims</c>: a file to write every section to, or the page when limit or cursor is given; the answer carries its receipt.</param>
/// <param name="Force">Whether <c>out</c> may replace an existing file.</param>
/// <param name="Wording">Whether to scan Guide text for wording the don't-use rules refuse, in place of the grammar check; it reads every section and blocks nothing.</param>
/// <param name="File">With <c>wording</c>: a Markdown file to scan in place of the Baseline's sections; the command line only.</param>
/// <param name="Allow">With <c>wording</c>: short ids and terms to let pass, on top of the ones the Guide defines; the command line only.</param>
/// <param name="NextStep">Builds the command that reads the page after this one from its cursor; the page is cut to fit the budget with that command in it.</param>
public sealed record GdrCheckRequest(string ProjectPath, BaselineToken? ExpectedBaseline = null, bool RunBlocks = true, int BlockTimeoutSeconds = 60,
    bool BuildIndex = false, bool Claims = false, string? Approved = null, string? At = null, int? Limit = null, string? Cursor = null, string? Out = null,
    bool Force = false, bool Wording = false,
    [property: System.Text.Json.Serialization.JsonIgnore] string? File = null,
    [property: System.Text.Json.Serialization.JsonIgnore] IReadOnlyList<string>? Allow = null,
    [property: System.Text.Json.Serialization.JsonIgnore] Func<string, string>? NextStep = null);


/// <summary>Stages the saved tables of a Grammar Guide section's query blocks, or of every section's, in a Draft (ADR 0005).</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Id">The section number or canonical id of one section; null refreshes every section that has a query block.</param>
/// <param name="Draft">The name of an existing Draft to stage into; null stages into the pending changes.</param>
/// <param name="QueryId">The <c>id</c> of one query block to refresh; null refreshes every block of the section.</param>
public sealed record GdrRefreshTablesRequest(string ProjectPath, string? Id = null, string? Draft = null, string? QueryId = null);
