using System.Text.Json;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Commands.Catalog;

namespace SIL.Motif.Commands;

/// <summary>Chooses which parser engine, XAmple or HermitCrab, FieldWorks runs for the project.</summary>
internal sealed class SetActiveParserDefinition : ComposerDefinition<SetActiveParserIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-set-active-parser";

    /// <inheritdoc />
    public override string Composer => "SetActiveParser";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["phonological-rules"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Choice("expectedActiveParser", ["XAmple", "HC"]),
        Field.Choice("activeParser", ["XAmple", "HC"], required: true));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_set_active_parser");

    /// <inheritdoc />
    public override SetActiveParserIntent Parse(JsonElement authored) =>
        SetActiveParserIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, SetActiveParserIntent intent) =>
        SetActiveParserComposer.Build(context.Cache, intent);
}
