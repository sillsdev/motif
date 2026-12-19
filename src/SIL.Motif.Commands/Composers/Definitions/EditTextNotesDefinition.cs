using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands;

/// <summary>Sets or replaces the Note of existing Text segments in bulk.</summary>
internal sealed class EditTextNotesDefinition : ComposerDefinition<EditTextNotesIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-edit-text-notes";
    /// <inheritdoc />
    public override string Composer => "EditTextNotes";
    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["texts-and-analyses"];
    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Text("analysisWs"),
        Field.Nested("edits", IntentShape.Of(
            Field.Text("text", required: true),
            Field.Number("segment"),
            Field.Text("word"),
            Field.Text("note", required: true),
            Field.Text("at")).AtMostOne("segment", "word"), required: true, many: true));
    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, AgentTool: false);
    /// <inheritdoc />
    public override bool ScopeDependenciesToOperation => true;

    /// <inheritdoc />
    public override IReadOnlyCollection<Guid>? ExtraDependencyReferences(LcmCache cache, OperationEnvelope operation) =>
        operation.Kind == EditTextNotesOperationKinds.Set &&
        operation.Target is { } target &&
        cache.ServiceLocator.GetInstance<ICmObjectRepository>().TryGetObject(target.ToGuid(), out var found) &&
        found is ISegment segment && segment.OwnerOfClass<IText>() is { } text
            ? [text.Guid]
            : null;

    /// <inheritdoc />
    public override EditTextNotesIntent Parse(JsonElement authored) => EditTextNotesIntentParser.Parse(authored);
    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, EditTextNotesIntent intent) =>
        EditTextNotesComposer.Build(context.Cache, intent, context.MintId);

    /// <inheritdoc />
    public override IReadOnlyList<ComposedRelatedObject>? RelatedObjects(LcmCache cache, EditTextNotesIntent intent) =>
        intent.NormalizedEdits == 0 ? null : [new(EditTextNotesComposer.NormalizedKind, "nfd",
            $"Normalized {intent.NormalizedEdits} of {intent.Edits.Count} edit(s) to NFD (canonical equivalence); the Notes are stored as NFD.")];
}
