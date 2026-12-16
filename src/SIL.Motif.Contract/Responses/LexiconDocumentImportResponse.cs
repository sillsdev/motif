using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Responses;

/// <summary>One stem of a lexicon document that was not staged because it cannot be mapped to a new entry.</summary>
/// <param name="Id">The stem's <c>pgl_</c> id in the document.</param>
/// <param name="Stem">The stem.</param>
/// <param name="Reason">Why it has no entry creation.</param>
public sealed record LexiconDocumentUnmapped(string Id, string Stem, string Reason);

/// <summary>One stem that is staged though an existing entry shares its form, category and gloss, because the two analyses differ.</summary>
/// <param name="Id">The stem's <c>pgl_</c> id in the document.</param>
/// <param name="Stem">The stem.</param>
/// <param name="ExistingEntry">The entry it nearly repeats.</param>
/// <param name="Origin">Where that entry is: the project, or the document.</param>
/// <param name="Differs">What differs, such as slots or inflection class.</param>
public sealed record LexiconDocumentNearMatch(string Id, string Stem, string ExistingEntry, string Origin, string Differs);

/// <summary>What a lexicon document import found, and with a Draft name what it staged.</summary>
/// <param name="Mode"><c>dry-run</c> or <c>staged</c>.</param>
/// <param name="GrammarName">The grammar the document was made from.</param>
/// <param name="Entries">How many entries the document holds.</param>
/// <param name="Staged">How many entry creations are, or would be, staged.</param>
/// <param name="SkippedIdentical">How many entries the project already has, by id or with the same form, category, gloss, slots, classes, features and environments.</param>
/// <param name="SkippedSuperseded">How many entries the document marks superseded by an official entry.</param>
/// <param name="UnmappedCount">How many entries cannot be mapped; <paramref name="Unmapped"/> lists one page of them.</param>
/// <param name="Unmapped">The entries that cannot be mapped, each with its reason.</param>
/// <param name="SourceGrammarFingerprint">The fingerprint of the grammar the document was made from, for the caller to compare with the grammar it uses; Motif does not compare it.</param>
/// <param name="NextCursor">The cursor of the next page of unmapped stems, or null at the end.</param>
/// <param name="DraftName">The Draft the entries were staged in; null for a dry run.</param>
/// <param name="ProposalId">The staged Proposal's id; null for a dry run.</param>
public sealed record LexiconDocumentImportResponse(string Mode, string GrammarName, int Entries, int Staged,
    int SkippedIdentical, int SkippedSuperseded, int UnmappedCount, IReadOnlyList<LexiconDocumentUnmapped> Unmapped,
    string SourceGrammarFingerprint, string? NextCursor = null, string? DraftName = null, string? ProposalId = null)
{
    /// <summary>The most near-matches a response lists; <see cref="NearMatchCount"/> has the total.</summary>
    public const int ListedNearMatchLimit = 25;

    /// <summary>How many staged stems nearly repeat an existing entry; null when none do.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? NearMatchCount { get; init; }

    /// <summary>The first near-matches, staged all the same; null when none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<LexiconDocumentNearMatch>? NearMatches { get; init; }
}
