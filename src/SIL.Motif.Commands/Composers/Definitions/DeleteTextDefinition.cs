using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Deletes a Text and the words only it held.</summary>
internal sealed class DeleteTextDefinition : ComposerDefinition<DeleteTextIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-delete-text";

    /// <inheritdoc />
    public override string Composer => "DeleteText";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["texts-and-analyses"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("text", IdRole.Target, required: true),
        Field.Text("expectedTitle", required: true));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_delete_text", AgentTool: false);

    /// <inheritdoc />
    public override DeleteTextIntent Parse(JsonElement authored) => DeleteTextComposer.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, DeleteTextIntent intent) =>
        DeleteTextComposer.Build(context.Cache, intent);
}
