using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Authors one phoneme with explicit grapheme codes in the first vernacular writing system.</summary>
internal sealed class AuthorPhonemeDefinition : ComposerDefinition<AuthorPhonemeIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-author-phoneme";

    /// <inheritdoc />
    public override string Composer => "AuthorPhoneme";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["sound-inventory"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Text("name", required: true),
        Field.Ids("representations", IdRole.Opaque, required: true),
        Field.Nested("features", PhonologicalRuleShapes.FeatureValue, many: true));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft,
            ToolText: new(15, _ => "Use a createdObjects[].id from this response in motif_add_natural_class or motif_add_environment."));

    /// <inheritdoc />
    public override AuthorPhonemeIntent Parse(JsonElement authored) =>
        AuthorPhonemeIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, AuthorPhonemeIntent intent) =>
        AuthorPhonemeComposer.Build(context.Cache, intent);
}
