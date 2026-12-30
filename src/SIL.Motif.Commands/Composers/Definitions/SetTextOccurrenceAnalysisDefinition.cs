using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Sets <c>Segment.AnalysesRS[index]</c> to an existing analysis, gloss, or bare wordform.</summary>
internal sealed class SetTextOccurrenceAnalysisDefinition : ComposerDefinition<SetTextOccurrenceAnalysisIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-set-text-occurrence-analysis";

    /// <inheritdoc />
    public override string Composer => "SetTextOccurrenceAnalysis";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["texts-and-analyses"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("segment", IdRole.Target, required: true),
        Field.Number("index", required: true),
        Field.Id("analysis", IdRole.Reference, required: true, nullable: true),
        Field.Id("text", IdRole.Reference),
        Field.Id("paragraph", IdRole.Reference));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_set_text_occurrence_analysis");

    /// <inheritdoc />
    public override ReplacementRule? Replaces { get; } = ReplacementRule.SameIdentity(
        SetTextOccurrenceAnalysisComposer.ReplacementKey,
        "An earlier intent in this batch already assigns the same Segment occurrence; author one edit.");

    /// <inheritdoc />
    public override SetTextOccurrenceAnalysisIntent Parse(JsonElement authored) =>
        SetTextOccurrenceAnalysisIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(
        ComposeContext context, SetTextOccurrenceAnalysisIntent intent) =>
        SetTextOccurrenceAnalysisComposer.Build(context.Cache, intent);
}
