using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Renames or describes one exception feature in place, keeping its id and every stem, affix and rule that uses it.</summary>
internal sealed class EditExceptionFeatureDefinition : ComposerDefinition<EditExceptionFeatureIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-edit-exception-feature";

    /// <inheritdoc />
    public override string Composer => "EditExceptionFeature";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["inflection-classes"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("target", IdRole.Target, required: true),
        Field.Text("ws", required: true),
        Field.Text("expectedName", required: true),
        Field.Text("name"),
        Field.Text("abbreviation"),
        Field.Text("description"));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_edit_exception_feature");

    /// <inheritdoc />
    public override EditExceptionFeatureIntent Parse(JsonElement authored) =>
        EditExceptionFeatureIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, EditExceptionFeatureIntent intent) =>
        EditExceptionFeatureComposer.Build(context.Cache, intent, context.MintId);

    /// <inheritdoc />
    public override IReadOnlyList<ComposedRelatedObject>? RelatedObjects(LcmCache cache, EditExceptionFeatureIntent intent) =>
        EditExceptionFeatureComposer.ReadAffectedUsers(cache, intent);
}
