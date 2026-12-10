namespace SIL.Motif.Contract.Responses;

/// <summary>One stem of a lexicon document that was not staged because it cannot be mapped to a new entry.</summary>
/// <param name="Id">The stem's <c>pgl_</c> id in the document.</param>
/// <param name="Stem">The stem.</param>
/// <param name="Reason">Why it has no entry creation.</param>
public sealed record LexiconDocumentUnmapped(string Id, string Stem, string Reason);

/// <summary>What a lexicon document import found, and with a Draft name what it staged.</summary>
/// <param name="Mode"><c>dry-run</c> or <c>staged</c>.</param>
/// <param name="GrammarName">The grammar the document was made from.</param>
/// <param name="Entries">How many entries the document holds.</param>
/// <param name="Staged">How many entry creations are, or would be, staged.</param>
/// <param name="SkippedIdentical">How many entries the project already has, by id or by form, category and gloss.</param>
/// <param name="SkippedSuperseded">How many entries the document marks superseded by an official entry.</param>
/// <param name="UnmappedCount">How many entries cannot be mapped; <paramref name="Unmapped"/> lists one page of them.</param>
/// <param name="Unmapped">The entries that cannot be mapped, each with its reason.</param>
/// <param name="SourceGrammarFingerprint">The fingerprint of the grammar the document was made from, for the caller to compare with the grammar it uses; Motif does not compare it.</param>
/// <param name="NextCursor">The cursor of the next page of unmapped stems, or null at the end.</param>
/// <param name="DraftName">The Draft the entries were staged in; null for a dry run.</param>
/// <param name="ProposalId">The staged Proposal's id; null for a dry run.</param>
public sealed record LexiconDocumentImportResponse(string Mode, string GrammarName, int Entries, int Staged,
    int SkippedIdentical, int SkippedSuperseded, int UnmappedCount, IReadOnlyList<LexiconDocumentUnmapped> Unmapped,
    string SourceGrammarFingerprint, string? NextCursor = null, string? DraftName = null, string? ProposalId = null);
