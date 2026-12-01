using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Stores one corpus wordform by form and writing system, doing nothing when the project already has it.</summary>
internal sealed class AuthorWordformDefinition : ComposerDefinition<AuthorWordformIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-author-wordform";
    /// <inheritdoc />
    public override string Composer => "AuthorWordform";
    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["texts-and-analyses"];
    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Text("form", required: true),
        Field.Text("writingSystem", required: true));
    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_author_wordform", AgentTool: false);
    /// <inheritdoc />
    public override AuthorWordformIntent Parse(JsonElement authored) => AuthorWordformIntentParser.Parse(authored);
    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, AuthorWordformIntent intent) =>
        AuthorWordformComposer.Build(context.Cache, intent);
}
