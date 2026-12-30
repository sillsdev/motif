using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Authors a lexical entry with its senses, grammatical info (MSA) and, for a complex form, its components.</summary>
internal sealed class AuthorLexicalEntryDefinition : ComposerDefinition<AuthorLexicalEntryIntent>
{
    private static readonly IntentShape InflFeat = IntentShape.Of(
        Field.Id("feature", IdRole.Reference, required: true),
        Field.Id("value", IdRole.Reference, required: true));

    private static readonly IntentShape Msa = IntentShape.Of(
        Field.Choice("kind", ["stem", "inflectional", "derivational", "unclassified"], required: true),
        Field.Id("category", IdRole.Reference, required: true),
        Field.Id("toCategory", IdRole.Reference, nullable: true),
        Field.Ids("slots", IdRole.Reference),
        Field.Id("inflectionClass", IdRole.Reference),
        Field.Ids("exceptionFeatures", IdRole.Reference),
        Field.Ids("fromPartsOfSpeech", IdRole.Reference),
        Field.Nested("inflFeats", InflFeat, many: true).OmitFromSchema());

    private static readonly IntentShape Sense = IntentShape.Of(
        Field.Text("gloss", required: true),
        Field.Text("definition"));

    /// <inheritdoc />
    public override string Verb => "compose-author-lexical-entry";

    /// <inheritdoc />
    public override string Composer => "AuthorLexicalEntry";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } =
        ["lexical-entries-and-glosses", "senses-and-definitions"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Text("form", required: true),
        Field.Text("formWs", required: true),
        Field.Id("morphType", IdRole.Reference, required: true),
        Field.Text("gloss"),
        Field.Text("analysisWs", required: true),
        Field.Text("definition"),
        Field.Ids("inflectionClasses", IdRole.Reference),
        Field.Ids("environments", IdRole.Reference),
        Field.Nested("msa", Msa, required: true).WithoutSchemaDescription(),
        Field.Nested("senses", Sense, many: true),
        Field.Ids("components", IdRole.Reference),
        Field.Text("complexFormType"),
        Field.Id("primary", IdRole.Reference),
        Field.Flag("abstract"));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_add_lexical_entry",
            ToolText: new(70, count => $"Draft now has {count} changes. Dry Run, try the new word with motif_explain, then Finalize; nothing touches the live project until Apply.",
                LastArguments: ["inflection_classes", "environments", "msa"]));

    /// <inheritdoc />
    public override AuthorLexicalEntryIntent Parse(JsonElement authored) =>
        AuthorLexicalEntryIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, AuthorLexicalEntryIntent intent) =>
        AuthorLexicalEntryComposer.Build(context.Cache, intent);

    /// <inheritdoc />
    public override IReadOnlyList<ComposedRelatedObject> RelatedObjects(LcmCache cache, AuthorLexicalEntryIntent intent) =>
        DerivationDirection.Read(cache, intent.Msa);
}
