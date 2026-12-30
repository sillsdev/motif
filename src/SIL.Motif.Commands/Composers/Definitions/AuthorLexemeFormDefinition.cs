using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Authors a lexeme form of a stated morph type on an existing entry, optionally with a sense gloss.</summary>
internal sealed class AuthorLexemeFormDefinition : ComposerDefinition<AuthorLexemeFormIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-author-lexeme-form";

    /// <inheritdoc />
    public override string Composer => "AuthorLexemeForm";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["lexical-entries-and-glosses"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("entry", IdRole.Target, required: true),
        Field.Id("morphType", IdRole.Reference, required: true),
        Field.Text("ws", required: true),
        Field.Text("text", required: true),
        Field.Ids("environments", IdRole.Reference),
        Field.Flag("isAbstract"),
        Field.Id("sense", IdRole.Reference),
        Field.Text("glossWs"),
        Field.Text("glossText"))
        .Together("sense", "glossWs", "glossText");

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_add_lexeme_form",
            CliUsage: "compose-author-lexeme-form --draft <name> --project <fwdata> --intent '{\"entry\":...,\"morphType\":...,\"ws\":...,\"text\":...}' [--json]",
            ToolText: new(5, count => $"Draft now has {count} changes. Check them with motif_dry_run before Finalize."));

    /// <inheritdoc />
    public override AuthorLexemeFormIntent Parse(JsonElement authored) => AuthorLexemeFormIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, AuthorLexemeFormIntent intent) =>
        AuthorLexemeFormComposer.Build(context.Cache, intent);
}
