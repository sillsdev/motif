using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Moves a part of speech, with its subcategories, under a parent part of speech or back to the top level.</summary>
internal sealed class EditPartOfSpeechParentDefinition : ComposerDefinition<EditPartOfSpeechParentIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-edit-part-of-speech-parent";

    /// <inheritdoc />
    public override string Composer => "EditPartOfSpeechParent";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["inflection-classes", "affix-slots-and-templates"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("partOfSpeech", IdRole.Target, required: true),
        Field.Id("parent", required: true, nullable: true));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, AgentTool: false);

    /// <inheritdoc />
    public override EditPartOfSpeechParentIntent Parse(JsonElement authored) => EditPartOfSpeechParentIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, EditPartOfSpeechParentIntent intent) =>
        EditPartOfSpeechParentComposer.Build(context.Cache, intent);
}
