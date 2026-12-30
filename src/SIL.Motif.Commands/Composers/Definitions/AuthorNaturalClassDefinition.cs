using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Authors one segment or feature-defined natural class.</summary>
internal sealed class AuthorNaturalClassDefinition : ComposerDefinition<AuthorNaturalClassIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-author-natural-class";

    /// <inheritdoc />
    public override string Composer => "AuthorNaturalClass";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["natural-classes"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Text("name", required: true),
        Field.Text("abbreviation", required: true),
        Field.Ids("members"),
        Field.Nested("features", PhonologicalRuleShapes.FeatureValue, many: true));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft,
            ToolText: new(20, _ => "Use a createdObjects[].id from this response in motif_add_environment."));

    /// <inheritdoc />
    public override AuthorNaturalClassIntent Parse(JsonElement authored) =>
        AuthorNaturalClassIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, AuthorNaturalClassIntent intent) =>
        AuthorNaturalClassComposer.Build(context.Cache, intent);
}
