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
    /// <summary>The words a Trial added because they use an edited object; null when the Trial added none.</summary>
    public TouchedReport? Touched { get; init; }

    /// <summary>Why a Trial that was not asked for touched words added none; null when it added them or none were wanted.</summary>
    public string? TouchedNotAddedReason { get; init; }

    /// <summary>Milliseconds this Trial queued behind another parse of the project before it started; null when it did not wait.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? WaitedMs { get; init; }
}

/// <summary>One object a Proposal edits and the attested words whose stored reading uses it.</summary>
/// <param name="Id">The object's canonical id.</param>
/// <param name="Kind">The LibLCM class of the object, or "not in Baseline" when the Baseline holds no such object.</param>
/// <param name="Name">The object's name, or null when it has none.</param>
/// <param name="Traced">False when the object could not be followed to words, so its word count means nothing.</param>
/// <param name="Words">How many Baseline words use the object, before any cap.</param>
/// <param name="Examples">The first of those words, in Baseline order, at most the example cap.</param>
/// <param name="NotAdded">How many of its words the Trial left out because of the cap.</param>
public sealed record TouchedObjectReport(string Id, string Kind, string? Name, bool Traced, int Words, IReadOnlyList<string> Examples, int NotAdded = 0);

/// <summary>The touched words of a Trial as their own section: what was added, what was left out, and per edited object.</summary>
/// <param name="Added">How many words the Trial added to the caller's list.</param>
/// <param name="Matched">How many words matched, before the cap.</param>
/// <param name="Cap">The most words one Trial adds.</param>
/// <param name="BaselineWords">How many words the Baseline Assessment holds, which is every word the match could find.</param>
/// <param name="AttestedWords">How many words the project's default Selection holds, or null when it is not known.</param>
/// <param name="Objects">Each edited object, in the Proposal's order.</param>
public sealed record TouchedReport(int Added, int Matched, int Cap, int BaselineWords, int? AttestedWords,
    IReadOnlyList<TouchedObjectReport> Objects)
{
    /// <summary>What the match does not follow, so a reader does not take the section as the whole effect of the edits.</summary>
    public string NotTraced { get; init; } = "";
}
