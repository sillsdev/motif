using SIL.Motif.Contract.Responses;
using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Requests;

/// <summary>Reads the one pending-changes Draft for a project, or the Draft of the Proposal named.</summary>
public sealed record PendingChangesRequest(string FwDataPath, string ProductVersion, string? ProposalId = null);

/// <summary>A change to one wordform, with a stored analysis id or an Assessment reading and its index.</summary>
public sealed record ChangeIntent(
    string ChangeId, string Kind, string WordformId, string Word,
    string? AssessmentId = null, ParseAnalysis? Reading = null, string? StoredAnalysisId = null,
    string? DisplayReading = null, int? ReadingIndex = null, string? OriginPage = null,
    OccurrenceAnchor? Occurrence = null)
{
    /// <summary>The staging group kept when this request restores a grouped set of changes.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GroupId { get; init; }
}

/// <summary>The Text occurrence whose sentence provided context for a collected decision.</summary>
/// <param name="TextId">The GUID of the Text containing the occurrence.</param>
/// <param name="ParagraphId">The GUID of the paragraph containing the occurrence.</param>
/// <param name="SegmentId">The GUID of the Segment containing the occurrence.</param>
/// <param name="Index">The zero-based position in the Segment's analysis sequence.</param>
public sealed record OccurrenceAnchor(Guid TextId, Guid ParagraphId, Guid SegmentId, int Index);

/// <summary>Writes one change only if the Draft still has the revision the caller read.</summary>
public sealed record PutPendingChangeRequest(
    string FwDataPath, string ProductVersion, string ExpectedRevision, ChangeIntent Change,
    string? ProposalId = null)
{
    /// <summary>The evidence identity that must still be current when the change is saved.</summary>
    public ExpectedContext? ExpectedContext { get; init; }
}

/// <summary>Accepts the missing parser readings for one word, one Selection, or one Text.</summary>
/// <param name="FwDataPath">The path to the FieldWorks project's <c>.fwdata</c> file.</param>
/// <param name="ProductVersion">The Motif product version expected by the caller.</param>
/// <param name="ExpectedRevision">The pending-change revision the caller expects to remain current.</param>
/// <param name="AssessmentId">The Assessment that contains the readings to accept.</param>
/// <param name="WordformId">The one wordform to accept, or <see langword="null"/> for another scope.</param>
/// <param name="TextId">The Text to accept, or <see langword="null"/> for another scope.</param>
/// <param name="Selection">Whether to use every word in the named Assessment's Selection.</param>
/// <param name="ProposalId">The Proposal whose Draft receives the readings, or <see langword="null"/> for pending changes.</param>
public sealed record AcceptNewSetRequest(
    string FwDataPath, string ProductVersion, string ExpectedRevision, string AssessmentId,
    string? WordformId = null, Guid? TextId = null, bool Selection = false, string? ProposalId = null);

/// <summary>Stages removal of one stored analysis from its wordform.</summary>
public sealed record RemoveAnalysisRequest(
    string FwDataPath, string ProductVersion, string ExpectedRevision,
    string? ChangeId = null, string? WordformId = null, string? Word = null, string? AnalysisId = null,
    IReadOnlyList<string>? AnalysisIds = null, Guid? TextId = null, string? ProposalId = null);

/// <summary>Removes pending changes only if the Draft still has the revision the caller read.</summary>
/// <param name="FwDataPath">The path to the FieldWorks project's <c>.fwdata</c> file.</param>
/// <param name="ProductVersion">The Motif product version expected by the caller.</param>
/// <param name="ExpectedRevision">The pending-change revision the caller expects to remain current.</param>
/// <param name="ChangeId">The id of the one change to remove; give exactly one of this, <paramref name="ChangeIds"/> and <paramref name="AllAgentStaged"/>.</param>
/// <param name="ProposalId">The Proposal whose Draft holds the change, or <see langword="null"/> for pending changes.</param>
/// <param name="ChangeIds">The ids of several changes to remove in one call; all are removed or none is.</param>
/// <param name="AllAgentStaged">Removes every change an agent staged; an agent caller is refused, removing nothing, when the Draft also holds changes a person staged.</param>
public sealed record RemovePendingChangeRequest(
    string FwDataPath, string ProductVersion, string ExpectedRevision, string? ChangeId = null, string? ProposalId = null,
    IReadOnlyList<string>? ChangeIds = null, bool AllAgentStaged = false);

/// <summary>Checks pending changes against the current Baseline and renews only fingerprints that still fit.</summary>
public sealed record RecheckPendingChangesRequest(
    string FwDataPath, string ProductVersion, string ExpectedRevision, string? ProposalId = null);

/// <summary>Refreshes one pending change's occurrence evidence when its semantic fit still holds.</summary>
public sealed record ReconfirmPendingChangeRequest(
    string FwDataPath, string ProductVersion, string ExpectedRevision, string ChangeId, string? ProposalId = null);
