using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Authors a closed morphosyntactic feature and its explicit named values.</summary>
internal sealed class AuthorInflectionFeatureDefinition : ComposerDefinition<AuthorInflectionFeatureIntent>
{
    private static readonly IntentShape Option = IntentShape.Of(
        Field.Text("name", required: true),
        Field.Text("abbreviation"),
        Field.Text("catalogSourceId"));

    /// <inheritdoc />
    public override string Verb => "compose-author-inflection-feature";

    /// <inheritdoc />
    public override string Composer => "AuthorInflectionFeature";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["inflection-features"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Text("name", required: true),
        Field.Text("ws", required: true),
        Field.Text("abbreviation"),
        Field.Nested("values", Option, required: true, many: true),
        Field.Ids("categories", IdRole.Reference).OmitFromSchema(),
        Field.Text("catalogSourceId"));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_add_inflection_feature",
            ToolText: new(55, _ => "Use the feature and value createdObjects[].id values in later composer calls; Dry Run and Trial before Finalize.",
                Notes: "\nDraftName: The Draft to append the authored operations to.\nIntentJson: The closed inflection feature input, resolved against the prepared Draft."));

    /// <inheritdoc />
    public override AuthorInflectionFeatureIntent Parse(JsonElement authored) =>
        AuthorInflectionFeatureIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, AuthorInflectionFeatureIntent intent) =>
        AuthorInflectionFeatureComposer.Build(context.Cache, intent);
}
