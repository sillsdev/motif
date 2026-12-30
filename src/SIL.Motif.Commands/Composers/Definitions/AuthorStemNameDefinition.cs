using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Authors a category-owned stem name with explicit feature regions.</summary>
internal sealed class AuthorStemNameDefinition : ComposerDefinition<AuthorStemNameIntent>
{
    private static readonly IntentShape FeatureChoice = IntentShape.Of(
        Field.Id("feature", IdRole.Reference, required: true),
        Field.Id("value", IdRole.Reference, required: true));

    /// <inheritdoc />
    public override string Verb => "compose-author-stem-name";

    /// <inheritdoc />
    public override string Composer => "AuthorStemName";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["stem-alternation"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("category", IdRole.Reference, required: true),
        Field.Text("name", required: true),
        Field.Text("ws", required: true),
        Field.Text("abbreviation"),
        Field.NestedGroups("regions", FeatureChoice, required: true));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_add_stem_name",
            ToolText: new(65, _ => "Attaching the created stem name to an allomorph is separate; Dry Run and Trial before Finalize.",
                Notes: "\nDraftName: The Draft to append the authored operations to.\nIntentJson: The closed stem name input, resolved against the prepared Draft."));

    /// <inheritdoc />
    public override AuthorStemNameIntent Parse(JsonElement authored) =>
        AuthorStemNameIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, AuthorStemNameIntent intent) =>
        AuthorStemNameComposer.Build(context.Cache, intent);
}
