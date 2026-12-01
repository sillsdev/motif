using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Makes or reuses a stem name, puts it on stem allomorphs and sets case-style Inflection Features on several affixes at once.</summary>
internal sealed class AuthorStemNameParadigmDefinition : ComposerDefinition<AuthorStemNameParadigmIntent>
{
    private static readonly IntentShape Choices = IntentShape.Of(
        Field.Id("feature", IdRole.Reference, required: true),
        Field.Id("value", IdRole.Reference, required: true));

    /// <inheritdoc />
    public override string Verb => "compose-author-stem-name-paradigm";

    /// <inheritdoc />
    public override string Composer => "AuthorStemNameParadigm";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["stem-alternation", "inflection-features"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("stemName", IdRole.Reference),
        Field.Id("category", IdRole.Reference),
        Field.Text("name"),
        Field.Text("ws"),
        Field.Text("abbreviation"),
        Field.Nested("regions", IntentShape.Of(Field.Nested("choices", Choices, required: true, many: true)), many: true),
        Field.Ids("allomorphs", IdRole.Target, required: true),
        Field.Nested("affixes", IntentShape.Of(
            Field.Id("msa", IdRole.Target, required: true),
            Field.Nested("inflFeats", Choices, required: true, many: true)), required: true, many: true))
        .Together("category", "name", "ws", "regions")
        .AtMostOne("stemName", "category");

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_author_stem_name_paradigm");

    /// <inheritdoc />
    public override AuthorStemNameParadigmIntent Parse(JsonElement authored) => AuthorStemNameParadigmIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, AuthorStemNameParadigmIntent intent) =>
        AuthorStemNameParadigmComposer.Build(context.Cache, intent, context.MintId);
}
