using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Adds or removes a lexical relation link (synonym, antonym, compare, part-whole, etc.) between two entries or senses.</summary>
internal sealed class EditLexicalRelationDefinition : ComposerDefinition<EditLexicalRelationIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-edit-lexical-relation";

    /// <inheritdoc />
    public override string Composer => "EditLexicalRelation";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["lexical-entries-and-glosses"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Choice("action", ["add", "remove"], required: true),
        Field.Id("relationType", IdRole.Reference, required: true),
        Field.Id("from", IdRole.Target, required: true),
        Field.Id("to", IdRole.Reference, required: true));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_edit_lexical_relation");

    /// <inheritdoc />
    public override EditLexicalRelationIntent Parse(JsonElement authored) =>
        EditLexicalRelationComposer.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, EditLexicalRelationIntent intent) =>
        EditLexicalRelationComposer.Build(context.Cache, intent);
}
