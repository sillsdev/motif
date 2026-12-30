using System.Globalization;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>Sets <c>Segment.AnalysesRS[index]</c> to a WfiAnalysis, WfiGloss, or bare WfiWordform.</summary>
/// <param name="Segment">Canonical id of the <c>Segment</c> containing the occurrence.</param>
/// <param name="Index">0-based index into <c>Segment.AnalysesRS</c>.</param>
/// <param name="Analysis">Target analysis/gloss/wordform id, or <c>null</c> to reset to wordform.</param>
/// <param name="Text">Optional owning <c>Text</c> id cross-check.</param>
/// <param name="Paragraph">Optional owning <c>StTxtPara</c> id cross-check.</param>
public sealed record SetTextOccurrenceAnalysisIntent(
    CanonicalId Segment,
    int Index,
    CanonicalId? Analysis,
    CanonicalId? Text = null,
    CanonicalId? Paragraph = null);

/// <summary>Parses the closed JSON intent for setting a text occurrence's analysis or gloss.</summary>
public static class SetTextOccurrenceAnalysisIntentParser
{
    private const string ConstructName = "SetTextOccurrenceAnalysis";

    /// <summary>Reads <c>segment</c>, <c>index</c>, <c>analysis</c>, and optional owner ids.</summary>
    public static SetTextOccurrenceAnalysisIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, ConstructName, "segment", "index", "analysis", "text", "paragraph");
        var segment = SoundSystemIntentParsing.Id(authored, "segment");
        if (!authored.TryGetProperty("index", out var indexElement) ||
            indexElement.ValueKind != JsonValueKind.Number ||
            !indexElement.TryGetInt32(out var index) ||
            index < 0)
            throw new ContractParseException($"'{ConstructName}': 'index' must be a non-negative integer.");
        if (!authored.TryGetProperty("analysis", out var analysisElement))
            throw new ContractParseException($"'{ConstructName}': 'analysis' is required (id or null to reset).");
        CanonicalId? analysis = analysisElement.ValueKind == JsonValueKind.Null
            ? null
            : SoundSystemIntentParsing.Id(authored, "analysis");
        CanonicalId? text = authored.TryGetProperty("text", out _)
            ? SoundSystemIntentParsing.Id(authored, "text") : null;
        CanonicalId? paragraph = authored.TryGetProperty("paragraph", out _)
            ? SoundSystemIntentParsing.Id(authored, "paragraph") : null;
        return new SetTextOccurrenceAnalysisIntent(segment, index, analysis, text, paragraph);
    }
}

/// <summary>Builds the operation that assigns one project text occurrence's analysis or gloss.</summary>
public static class SetTextOccurrenceAnalysisComposer
{
    private const string ConstructName = "SetTextOccurrenceAnalysis";
    private const string Rationale =
        "Authored by the SetTextOccurrenceAnalysis composer: assigns the chosen analysis, gloss, or bare " +
        "wordform to a project text occurrence without changing human approvals.";

    /// <summary>Builds the single write, or an empty list when the slot already holds the target.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, SetTextOccurrenceAnalysisIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);

        var segment = TextOccurrenceValidation.ResolveSegment(
            cache, intent.Segment, intent.Text, intent.Paragraph, ConstructName);
        var (current, wordform) = TextOccurrenceValidation.ResolveOccurrence(
            segment, intent.Index, ConstructName);
        var target = intent.Analysis is { } analysisId
            ? TextOccurrenceValidation.ResolveTargetAnalysis(cache, analysisId, wordform, ConstructName)
            : wordform;

        if (current.Guid == target.Guid) return [];

        var targetId = CanonicalId.FromGuid(target.Guid);
        var wordformId = CanonicalId.FromGuid(wordform.Guid);
        return
        [
            new OperationEnvelope(
                operationId: CanonicalId.Mint(),
                kind: TextOccurrenceAnalysisOperationKinds.Set,
                target: CanonicalId.FromGuid(segment.Guid),
                after: JsonSerializer.SerializeToElement(new
                {
                    index = intent.Index,
                    analysis = targetId.Value,
                    wordform = wordformId.Value,
                }),
                rationale: Rationale),
        ];
    }

    /// <summary>Computes the batch replacement key for a single segment occurrence slot.</summary>
    public static string? ReplacementKey(JsonElement authored) =>
        authored.ValueKind == JsonValueKind.Object &&
        authored.TryGetProperty("segment", out var segment) && segment.ValueKind == JsonValueKind.String &&
        ObjectId.TryParse(segment.GetString(), out var segmentId) &&
        authored.TryGetProperty("index", out var index) && index.ValueKind == JsonValueKind.Number &&
        index.TryGetInt32(out var value) && value >= 0
            ? segmentId.Value + "|" + value.ToString(CultureInfo.InvariantCulture)
            : null;
}
