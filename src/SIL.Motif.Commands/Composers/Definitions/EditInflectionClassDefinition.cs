using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Renames or describes one inflection class in place, keeping its id, hierarchy and every reference to it.</summary>
internal sealed class EditInflectionClassDefinition : ComposerDefinition<EditInflectionClassIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-edit-inflection-class";

    /// <inheritdoc />
    public override string Composer => "EditInflectionClass";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["inflection-classes", "noun-class-and-gender"];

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
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_edit_inflection_class");

    /// <inheritdoc />
    public override EditInflectionClassIntent Parse(JsonElement authored) =>
        EditInflectionClassIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, EditInflectionClassIntent intent) =>
        EditInflectionClassComposer.Build(context.Cache, intent, context.MintId);

    /// <inheritdoc />
    public override IReadOnlyList<ComposedRelatedObject>? RelatedObjects(LcmCache cache, EditInflectionClassIntent intent) =>
        EditInflectionClassComposer.ReadAffectedUsers(cache, intent);
}
