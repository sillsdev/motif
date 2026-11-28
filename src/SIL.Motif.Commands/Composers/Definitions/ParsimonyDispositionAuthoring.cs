using System.Text.Json;
using System.Text.Json.Serialization;
using SIL.Motif.Contract.HumanJudgments;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Writes the authored form of a Parsimony disposition that a finding-based command stages in a draft.</summary>
internal static class ParsimonyDispositionAuthoring
{
    /// <summary>The authored form of an intent built in code, the one the parser reads back and a draft records.</summary>
    internal static JsonElement ToAuthored(RecordParsimonyDispositionIntent intent) =>
        JsonSerializer.SerializeToElement(new
        {
            recordTypeId = intent.RecordTypeId.Value,
            intent.MeasureId,
            intent.Subject,
            intent.Disposition,
            intent.EvidenceDigest,
            intent.EvidenceContract,
            intent.SubjectCaption,
            intent.MeasureCaption,
            intent.Reason,
            intent.Question,
            reportId = intent.ReportId?.Value,
        }, AuthoredOptions);

    private static readonly JsonSerializerOptions AuthoredOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters =
        {
            new ClosedJudgmentEnumConverter<JudgmentEdgeRole>(),
            new ClosedJudgmentEnumConverter<JudgmentGroupRole>(),
        },
    };
}
