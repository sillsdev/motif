using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Moves an inflection class, with its subclasses, under a parent class or back to the top level.</summary>
internal sealed class EditInflectionClassParentDefinition : ComposerDefinition<EditInflectionClassParentIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-edit-inflection-class-parent";

    /// <inheritdoc />
    public override string Composer => "EditInflectionClassParent";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["inflection-classes", "noun-class-and-gender"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("class", IdRole.Target, required: true),
        Field.Id("parent", required: true, nullable: true));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.AdvancedAi, AgentClass.Draft, AgentTool: false);

    /// <inheritdoc />
    public override EditInflectionClassParentIntent Parse(JsonElement authored) => EditInflectionClassParentIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, EditInflectionClassParentIntent intent) =>
        EditInflectionClassParentComposer.Build(context.Cache, intent);
}
