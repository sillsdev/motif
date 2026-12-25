using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Renames a stem name, moves it to another part of speech, and adds or removes its regions.</summary>
internal sealed class EditStemNameDefinition : ComposerDefinition<EditStemNameIntent>
{
    private static readonly IntentShape Region = IntentShape.Of(
        Field.Nested("choices", IntentShape.Of(
            Field.Id("feature", IdRole.Reference, required: true),
            Field.Id("value", IdRole.Reference, required: true)), required: true, many: true));

    /// <inheritdoc />
    public override string Verb => "compose-edit-stem-name";

    /// <inheritdoc />
    public override string Composer => "EditStemName";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["stem-alternation"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("target", IdRole.Target, required: true),
        Field.Text("expectedName", required: true),
        Field.Text("name"),
        Field.Text("ws"),
        Field.Id("ownerPartOfSpeech", IdRole.Reference),
        Field.Nested("addRegions", Region, many: true),
        Field.Nested("removeRegions", Region, many: true))
        .Together("name", "ws");

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_edit_stem_name");

    /// <inheritdoc />
    public override EditStemNameIntent Parse(JsonElement authored) => EditStemNameIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, EditStemNameIntent intent) =>
        EditStemNameComposer.Build(context.Cache, intent, context.MintId);

    /// <inheritdoc />
    public override IReadOnlyList<ComposedRelatedObject>? RelatedObjects(LcmCache cache, EditStemNameIntent intent) =>
        EditStemNameComposer.ReadAffectedUsers(cache, intent);
}
