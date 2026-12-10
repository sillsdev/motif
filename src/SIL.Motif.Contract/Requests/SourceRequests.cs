using SIL.Motif.Contract.Baselines;

namespace SIL.Motif.Contract.Requests;

/// <summary>Lists the Motif Sources of the current Baseline.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="All">Whether to list Removed Sources too; they are hidden otherwise.</param>
/// <param name="ExpectedBaseline">The required Baseline identity; null accepts the current Baseline.</param>
/// <param name="Limit">The most rows to return, from 1 to 200. Leave it out and the page fills the 8 KB read budget and names the total.</param>
/// <param name="Cursor">The previous page's nextCursor, or null for the first page.</param>
public sealed record SourceListRequest(string ProjectPath, bool All = false, BaselineToken? ExpectedBaseline = null, int? Limit = null, string? Cursor = null);

/// <summary>Reads one Source: its Context as book and chapter ranges, its folder on this machine and its status.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Id">The Source id, such as <c>WEB</c>; matched ignoring case.</param>
/// <param name="ExpectedBaseline">The required Baseline identity; null accepts the current Baseline.</param>
/// <param name="Limit">The most corpus Documents to return, from 1 to 200. Leave it out and the page fills the 8 KB read budget and names the total.</param>
/// <param name="Cursor">The previous page's nextCursor, or null for the first page.</param>
public sealed record SourceShowRequest(string ProjectPath, string Id, BaselineToken? ExpectedBaseline = null, int? Limit = null, string? Cursor = null);

/// <summary>Says where a chapter sits in each Source: in its Context, the person's Current chapter, or later.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Ref">The chapter, such as <c>MAT 5</c>.</param>
/// <param name="Source">One Source id; null asks every Active Source.</param>
/// <param name="ExpectedBaseline">The required Baseline identity; null accepts the current Baseline.</param>
/// <param name="Limit">The most places to return, from 1 to 200. Leave it out and the page fills the 8 KB read budget and names the total.</param>
/// <param name="Cursor">The previous page's nextCursor, or null for the first page.</param>
public sealed record SourceWhereRequest(string ProjectPath, string Ref, string? Source = null, BaselineToken? ExpectedBaseline = null, int? Limit = null, string? Cursor = null);

/// <summary>Reads the Current chapter of each Source from this machine's local file.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Source">One Source id; null reads every Source that has a Current chapter.</param>
/// <param name="ExpectedBaseline">The required Baseline identity; null accepts the current Baseline.</param>
public sealed record CurrentGetRequest(string ProjectPath, string? Source = null, BaselineToken? ExpectedBaseline = null);

/// <summary>Records the folder of a Source on this machine. Local and instant: no Draft.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Source">The Source id; it must be in the project's Source list.</param>
/// <param name="Path">The existing Paratext project folder.</param>
public sealed record SourceSetFolderRequest(string ProjectPath, string Source, string Path);

/// <summary>Forgets the folder of a Source on this machine.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Source">The Source id; it must be in the project's Source list.</param>
public sealed record SourceClearFolderRequest(string ProjectPath, string Source);

/// <summary>Makes a chapter the Current chapter of a Source on this machine.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Source">The Source id; it must be in the project's Source list.</param>
/// <param name="Ref">The chapter, such as <c>MAT 5</c>.</param>
public sealed record CurrentSetRequest(string ProjectPath, string Source, string Ref);

/// <summary>Forgets the Current chapter of a Source on this machine.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Source">The Source id; it must be in the project's Source list.</param>
public sealed record CurrentClearRequest(string ProjectPath, string Source);

/// <summary>Stages a new Source in the pending changes; the project is not written until the changes are applied.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Id">The new Source id, such as <c>WEB</c>; never one used before, in any letter case.</param>
/// <param name="Name">The display name.</param>
/// <param name="Versification">The versification the Context is written in, such as <c>English</c>; Paratext only.</param>
/// <param name="Context">The books and chapters the Source covers, such as <c>MAT-JHN; PSA 1-50</c>; Paratext only.</param>
/// <param name="Kind">The kind of Source: <c>paratext</c>, <c>corpus</c>, <c>word-list</c> or <c>non-word</c>.</param>
/// <param name="Folder">The Paratext folder on this machine; recorded in the local file at once when the add is staged.</param>
/// <param name="Path">The folder or file of a Source that is not Paratext, relative to the project's corpora folder.</param>
/// <param name="Origin">Where the material came from; not Paratext.</param>
/// <param name="Licence">The licence of the material; not Paratext.</param>
/// <param name="Filter">A query expression that selects the words to read; not Paratext. Checked when staged.</param>
/// <param name="Provenance">For a corpus Source, how its material was collected; kept in the corpus sidecar.</param>
/// <param name="Bundle">For a corpus Source, a bundle file a fetching tool wrote; its Documents and provenance are taken in, and its corpus id must be the Source id.</param>
public sealed record SourceAddRequest(
    string ProjectPath, string Id, string Name, string Versification = "", string Context = "",
    string Kind = "paratext", string? Folder = null, string? Path = null, string? Origin = null, string? Licence = null,
    string? Filter = null, SourceCorpusProvenance? Provenance = null, string? Bundle = null);

/// <summary>How a corpus Source's material was collected, kept with its Documents in the corpus sidecar.</summary>
/// <param name="Uri">Where the material came from, when it has an address.</param>
/// <param name="Tokeniser">The name of the tokeniser that splits its text into words.</param>
/// <param name="TokeniserVersion">The version of that tokeniser.</param>
/// <param name="TokeniserNotes">Notes on how the text was tokenised.</param>
/// <param name="LicenceBasis">Why the licence capabilities are what they are.</param>
/// <param name="MayDerive">Whether derived artefacts such as n-gram models are permitted; null when not established.</param>
/// <param name="MayRedistribute">Whether the material may be redistributed; null when not established.</param>
/// <param name="MayUseCommercially">Whether commercial use is permitted; null when not established.</param>
/// <param name="RequiresAttribution">Whether attribution is required; null means yes.</param>
public sealed record SourceCorpusProvenance(
    string? Uri = null, string? Tokeniser = null, string? TokeniserVersion = null, string? TokeniserNotes = null,
    string? LicenceBasis = null, bool? MayDerive = null, bool? MayRedistribute = null, bool? MayUseCommercially = null,
    bool? RequiresAttribution = null);

/// <summary>Stages a new display name for a Source.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Source">The Source id, in the project or staged.</param>
/// <param name="Name">The new display name.</param>
public sealed record SourceSetNameRequest(string ProjectPath, string Source, string Name);

/// <summary>Stages a new Context for a Source.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Source">The Source id, in the project or staged.</param>
/// <param name="Context">The new books and chapters, in the Source's versification.</param>
public sealed record SourceSetContextRequest(string ProjectPath, string Source, string Context);

/// <summary>Stages a new versification for a Source; its Context must still read in it.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Source">The Source id, in the project or staged.</param>
/// <param name="Versification">The new versification name.</param>
public sealed record SourceSetVersificationRequest(string ProjectPath, string Source, string Versification);

/// <summary>Stages the removal of a Source: its status becomes Removed, the item and its id stay.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Source">The Source id, in the project or staged.</param>
public sealed record SourceRemoveRequest(string ProjectPath, string Source);

/// <summary>Stages the restoring of a Removed Source: its status becomes Active.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Source">The Source id, in the project or staged.</param>
public sealed record SourceRestoreRequest(string ProjectPath, string Source);

/// <summary>
/// Stages the approval of one Occurrence of a Paratext Source: to Approve an Occurrence is to choose the analysis it
/// has. Give a stored analysis, or a parser reading with its wordform to add the analysis in the same Draft.
/// </summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Source">The Source id; it must be a Paratext Source in the project's Source list.</param>
/// <param name="Anchor">The Occurrence, such as <c>MAT 5:3#2</c>.</param>
/// <param name="Analysis">The stored analysis to choose; give this or <paramref name="Reading"/> with <paramref name="Wordform"/>.</param>
/// <param name="Wordform">The stored wordform a parser reading belongs to.</param>
/// <param name="Reading">The parser reading as JSON, in the shape of a parse analysis.</param>
/// <param name="Bulk">Whether to approve the same analysis at every other Occurrence of the same wordform in the Source.</param>
public sealed record SourceApproveRequest(
    string ProjectPath, string Source, string Anchor, string? Analysis = null, string? Wordform = null,
    string? Reading = null, bool Bulk = false);

/// <summary>Stages clearing the approval at one Occurrence of a Source, which returns it to a guess.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Source">The Source id; it must be in the project's Source list.</param>
/// <param name="Anchor">The Occurrence, such as <c>MAT 5:3#2</c>.</param>
public sealed record SourceClearApprovalRequest(string ProjectPath, string Source, string Anchor);
