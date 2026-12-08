using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Deletes one stem name that no stem allomorph, affix or other stem name uses.</summary>
internal sealed class DeleteStemNameDefinition : ComposerDefinition<DeleteStemNameIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-delete-stem-name";

    /// <inheritdoc />
    public override string Composer => "DeleteStemName";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["stem-alternation"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("target", IdRole.Target, required: true),
        Field.Text("expectedName", required: true));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_delete_stem_name");

    /// <inheritdoc />
    public override DeleteStemNameIntent Parse(JsonElement authored) => DeleteStemNameIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, DeleteStemNameIntent intent) =>
        DeleteStemNameComposer.Build(context.Cache, intent);

    /// <inheritdoc />
    public override IReadOnlyList<ComposedRelatedObject>? RelatedObjects(LcmCache cache, DeleteStemNameIntent intent) =>
        DeleteStemNameComposer.ReadAffected(cache, intent);
}
