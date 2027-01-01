using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.HandAnalyses;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record HandAnalysisDiagnostic(string Code, string Pointer, string Message,
    IReadOnlyList<Guid>? Matches = null, string? Consequence = null);

/// <summary>Committed annotation result for the full-fidelity Home; check never manufactures audit or revision ids.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record HandAnalysisResponse(bool Ok, Guid RequestId, string HomeRevision, string ExpectationRevision,
    string AuditId, bool Changed, Guid? WordformId, Guid? AnalysisId, Guid? GlossId, IReadOnlyList<Guid> BundleIds,
    IReadOnlyDictionary<string, Guid> CreationIds, IReadOnlyDictionary<string, Guid> PieceBundleIds,
    IReadOnlyList<Guid> ReusedIds, IReadOnlyList<Guid> CreatedIds,
    IReadOnlyList<Guid> CompletedIds, IReadOnlyList<Guid> DeletedIds, string OccurrenceStatus,
    IReadOnlyList<HandAnalysisDiagnostic> Warnings);
