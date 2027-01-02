using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Adds a part of speech at the top level or under an existing category.</summary>
internal sealed class AuthorPartOfSpeechDefinition : ComposerDefinition<AuthorPartOfSpeechIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-author-part-of-speech";

    /// <inheritdoc />
    public override string Composer => "AuthorPartOfSpeech";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } =
        ["lexical-entries-and-glosses", "inflection-classes", "affix-slots-and-templates"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Text("name", required: true),
        Field.Text("ws", required: true),
        Field.Text("abbreviation"),
        Field.Id("parent"),
        Field.Text("catalogSourceId"));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft,
            ToolText: new(80, count => $"Draft now has {count} changes. Use a createdObjects[].id as the category of new entries, slots and affixes; Dry Run, then Finalize; nothing touches the live project until Apply."));

    /// <inheritdoc />
    public override AuthorPartOfSpeechIntent Parse(JsonElement authored) =>
        AuthorPartOfSpeechIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, AuthorPartOfSpeechIntent intent) =>
        AuthorPartOfSpeechComposer.Build(context.Cache, intent, context.MintId);
}
