using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Creates an irregularly inflected variant type with optional slots and inflection features.</summary>
internal sealed class AuthorVariantTypeDefinition : ComposerDefinition<AuthorVariantTypeIntent>
{
    private static readonly IntentShape FeatureChoice = IntentShape.Of(
        Field.Id("feature", IdRole.Reference, required: true),
        Field.Id("value", IdRole.Reference, required: true));

    /// <inheritdoc />
    public override string Verb => "compose-author-variant-type";

    /// <inheritdoc />
    public override string Composer => "AuthorVariantType";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["inflection-features", "lexical-entries-and-glosses"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Text("name", required: true),
        Field.Text("ws", required: true),
        Field.Text("abbreviation"),
        Field.Text("glossPrepend"),
        Field.Text("glossAppend"),
        Field.Id("parent", IdRole.Reference),
        Field.Ids("slots", IdRole.Reference),
        Field.Nested("features", FeatureChoice, many: true));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_author_variant_type");

    /// <inheritdoc />
    public override AuthorVariantTypeIntent Parse(JsonElement authored) =>
        AuthorVariantTypeIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, AuthorVariantTypeIntent intent) =>
        AuthorVariantTypeComposer.Build(context.Cache, intent, context.MintId);
}
