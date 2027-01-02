using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Adds an analysis writing system, as FieldWorks' Writing Systems, Add does.</summary>
internal sealed class AddAnalysisWritingSystemDefinition : ComposerDefinition<AddAnalysisWritingSystemIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-add-analysis-writing-system";

    /// <inheritdoc />
    public override string Composer => "AddAnalysisWritingSystem";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["lexical-entries-and-glosses"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Text("ws", required: true),
        Field.Text("name"));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_add_analysis_writing_system");

    /// <inheritdoc />
    public override AddAnalysisWritingSystemIntent Parse(JsonElement authored) =>
        AnalysisWritingSystemIntentParser.ParseAdd(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, AddAnalysisWritingSystemIntent intent) =>
        AddAnalysisWritingSystemComposer.Build(context.Cache, intent);
}
