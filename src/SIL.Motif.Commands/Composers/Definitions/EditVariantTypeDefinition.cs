using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Edits an existing irregularly inflected variant type's labels, slots and inflection features in place.</summary>
internal sealed class EditVariantTypeDefinition : ComposerDefinition<EditVariantTypeIntent>
{
    private static readonly IntentShape FeatureChoice = IntentShape.Of(
        Field.Id("feature", IdRole.Reference, required: true),
        Field.Id("value", IdRole.Reference, required: true));

    /// <inheritdoc />
    public override string Verb => "compose-edit-variant-type";

    /// <inheritdoc />
    public override string Composer => "EditVariantType";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["inflection-features", "lexical-entries-and-glosses"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("target", IdRole.Target, required: true),
        Field.Text("ws", required: true),
        Field.Text("expectedName", required: true),
        Field.Text("name"),
        Field.Text("abbreviation"),
        Field.Text("glossPrepend"),
        Field.Text("glossAppend"),
        Field.Ids("slots", IdRole.Reference),
        Field.Nested("features", FeatureChoice, many: true));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_edit_variant_type");

    /// <inheritdoc />
    public override EditVariantTypeIntent Parse(JsonElement authored) =>
        EditVariantTypeIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, EditVariantTypeIntent intent) =>
        EditVariantTypeComposer.Build(context.Cache, intent, context.MintId);

    /// <inheritdoc />
    public override IReadOnlyList<ComposedRelatedObject>? RelatedObjects(LcmCache cache, EditVariantTypeIntent intent) =>
        EditVariantTypeComposer.ReadAffectedUsers(cache, intent);
}
