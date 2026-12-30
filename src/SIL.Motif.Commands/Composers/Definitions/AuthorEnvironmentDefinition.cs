using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Authors a parser-visible phonological environment from typed left and right contexts.</summary>
internal sealed class AuthorEnvironmentDefinition : ComposerDefinition<AuthorEnvironmentIntent>
{
    internal static IntentShape Context { get; } = IntentShape.Of(
        Field.Id("phoneme", IdRole.Reference),
        Field.Id("naturalClass", IdRole.Reference),
        Field.Choice("boundary", ["word", "morpheme"]),
        Field.Id("boundaryMarker", IdRole.Reference),
        Field.Flag("optional").OmitFromSchema(),
        Field.Number("minimum").OmitFromSchema(),
        Field.Number("maximum").OmitFromSchema());

    /// <inheritdoc />
    public override string Verb => "compose-author-environment";

    /// <inheritdoc />
    public override string Composer => "AuthorEnvironment";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["phonological-rules", "conditioned-allomorphy"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Text("name", required: true),
        Field.Nested("left", Context, required: true, many: true),
        Field.Nested("right", Context, required: true, many: true));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_add_environment",
            ToolText: new(35, _ => "Run motif_dry_run and motif_trial on positive and negative words, revise, then Finalize."));

    /// <inheritdoc />
    public override AuthorEnvironmentIntent Parse(JsonElement authored) => AuthorEnvironmentIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, AuthorEnvironmentIntent intent) =>
        AuthorEnvironmentComposer.Build(context.Cache, intent);
}
