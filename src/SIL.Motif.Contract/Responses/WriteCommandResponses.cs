using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Responses;

/// <summary>
/// A Corpus created empty, with its origin and tokenisation recorded. <see cref="DerivationNote"/> is the
/// one line <c>source add</c> has always printed explaining whether derived artefacts (n-gram models,
/// published word lists) are permitted from this Corpus, computed once here from its licence capabilities
/// so the CLI never needs a licence-capabilities decision of its own to reproduce it.
/// </summary>
public sealed record CorpusAddedResponse(
    string CorpusId,
    string Description,
    string? Uri,
    string? Licence,
    string Tokeniser,
    string TokeniserVersion,
    string DerivationNote);

/// <summary>One Document added to a Corpus, from a file on disk or a URL retrieved.</summary>
public sealed record CorpusDocumentAddedResponse(
    string CorpusId,
    string DocumentId,
    string Title,
    string Source,
    long CharacterCount,
    string ContentSha256,
    string? Licence);

/// <summary>
/// A whole corpus bundle ingested as a new Corpus. <see cref="DerivationRestrictions"/> and
/// <see cref="AccuracyClaimsNote"/> are the same two prose lines the bundle option of <c>source add</c> has always
/// printed, computed once here from the bundle's recorded provenance.
/// </summary>
public sealed record CorpusBundleAddedResponse(
    string CorpusId,
    int DocumentCount,
    string OriginDescription,
    string? Licence,
    string DerivationRestrictions,
    string AccuracyClaimsNote);

/// <summary>A durable job just entered the queue.</summary>
/// <param name="JobId">The queued job.</param>
/// <param name="Kind">The job kind.</param>
/// <param name="ProjectKey">The project workspace the job belongs to.</param>
/// <param name="Note">A sentence the caller shows once, such as a group left out; null when there is none.</param>
public sealed record JobEnqueuedResponse(string JobId, string Kind, string ProjectKey, string? Note = null)
{
    /// <summary>Milliseconds this Trial queued behind another parse of the project before it started; null when it did not wait.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? WaitedMs { get; init; }
}
