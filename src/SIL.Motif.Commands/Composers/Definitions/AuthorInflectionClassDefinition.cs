using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Adds an inflection class or subclass under an existing category.</summary>
internal sealed class AuthorInflectionClassDefinition : ComposerDefinition<AuthorInflectionClassIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-author-inflection-class";

    /// <inheritdoc />
    public override string Composer => "AuthorInflectionClass";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["inflection-classes", "noun-class-and-gender"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("category", required: true),
        Field.Text("name", required: true),
        Field.Text("ws", required: true),
        Field.Text("abbreviation"),
        Field.Id("parent"));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft,
            ToolText: new(60, _ => "Use a createdObjects[].id from this response when authoring a stem; Dry Run and Trial before Finalize.",
                Notes: "\nDraftName: The Draft to append the authored operations to.\nIntentJson: The closed inflection class input, resolved against the prepared Draft."));

    /// <inheritdoc />
    public override AuthorInflectionClassIntent Parse(JsonElement authored) =>
        AuthorInflectionClassIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, AuthorInflectionClassIntent intent) =>
        AuthorInflectionClassComposer.Build(context.Cache, intent, context.MintId);
}
