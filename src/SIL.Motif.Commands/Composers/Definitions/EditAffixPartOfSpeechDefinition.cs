using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Sets the part of speech of one affix analysis after checking its current value.</summary>
internal sealed class EditAffixPartOfSpeechDefinition : ComposerDefinition<EditAffixPartOfSpeechIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-edit-affix-part-of-speech";

    /// <inheritdoc />
    public override string Composer => "EditAffixPartOfSpeech";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["affix-slots-and-templates"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("target", IdRole.Target, required: true),
        Field.Id("expectedPartOfSpeech", required: true, nullable: true),
        Field.Id("partOfSpeech", required: true, nullable: true),
        Field.Choice("side", ["from", "to"]));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_edit_affix_part_of_speech", AgentTool: false);

    /// <inheritdoc />
    public override EditAffixPartOfSpeechIntent Parse(JsonElement authored) => EditAffixPartOfSpeechIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, EditAffixPartOfSpeechIntent intent) =>
        EditAffixPartOfSpeechComposer.Build(context.Cache, intent);
}
