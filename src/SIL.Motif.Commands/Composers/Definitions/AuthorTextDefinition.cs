using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Stages a Text with LibLCM segment and word boundaries and optional annotations.</summary>
internal sealed class AuthorTextDefinition : ComposerDefinition<AuthorTextIntent>
{
    private static readonly IntentShape Segment = IntentShape.Of(
        Field.Text("text", required: true),
        Field.Text("freeTranslation"),
        Field.Text("literalTranslation"),
        Field.Ids("notes", IdRole.Opaque));

    private static readonly IntentShape Paragraph = IntentShape.Of(
        Field.StringArrayOrNested("segments", Segment, required: true));

    /// <inheritdoc />
    public override string Verb => "compose-author-text";

    /// <inheritdoc />
    public override string Composer => "AuthorText";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["texts-and-analyses"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Text("title", required: true),
        Field.Text("ws", required: true),
        Field.Text("analysisWs"),
        Field.Nested("paragraphs", Paragraph, required: true, many: true));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_add_text",
            ToolText: new(135, count => $"Draft now has {count} changes. Created ids are listed in createdObjects. Run motif_dry_run, revise, then Finalize; nothing touches the live project until Apply.",
                Descriptions: new Dictionary<string, string> { ["draft"] = "The draft name from motif_start_proposal." }));

    /// <inheritdoc />
    public override AuthorTextIntent Parse(JsonElement authored) =>
        AuthorTextIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, AuthorTextIntent intent) =>
        AuthorTextDraftBuilder.Build(context.Cache, intent);

    /// <inheritdoc />
    public override IReadOnlyList<ComposedRelatedObject> RelatedObjects(LcmCache cache, AuthorTextIntent intent) =>
        AuthorTextExisting.Check(cache, intent) is { } held ? [held] : [];
}
