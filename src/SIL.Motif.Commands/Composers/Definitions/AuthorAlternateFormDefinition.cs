using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Authors one alternate stem or affix form under an existing lexical entry.</summary>
internal sealed class AuthorAlternateFormDefinition : ComposerDefinition<AuthorAlternateFormIntent>
{
    internal static IntentShape Placement { get; } = IntentShape.Of(
        Field.Id("after", IdRole.Reference),
        Field.Id("before", IdRole.Reference));

    /// <inheritdoc />
    public override string Verb => "compose-author-alternate-form";

    /// <inheritdoc />
    public override string Composer => "AuthorAlternateForm";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } =
        ["stem-alternation", "conditioned-allomorphy", "lexical-entries-and-glosses"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("entry", IdRole.Target, required: true),
        Field.Text("form", required: true),
        Field.Text("formWs", required: true),
        Field.Id("morphType", IdRole.Reference, required: true),
        Field.Ids("environments", IdRole.Reference),
        Field.Ids("inflectionClasses", IdRole.Reference),
        Field.Nested("placement", Placement).WithoutSchemaDescription(),
        Field.Id("stemName", IdRole.Reference).OmitFromSchema());

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_add_alternate_form",
            ToolText: new(75, count => $"Draft now has {count} changes. Dry Run, try the affected words with motif_explain, then Finalize; nothing touches the live project until Apply."));

    /// <inheritdoc />
    public override AuthorAlternateFormIntent Parse(JsonElement authored) =>
        AuthorAlternateFormIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, AuthorAlternateFormIntent intent) =>
        AuthorAlternateFormComposer.Build(context.Cache, intent);
}
