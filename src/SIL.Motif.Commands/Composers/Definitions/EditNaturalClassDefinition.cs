using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands;

/// <summary>Changes the segment members of one existing natural class after checking its current identities.</summary>
internal sealed class EditNaturalClassDefinition : ComposerDefinition<EditNaturalClassIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-edit-natural-class";

    /// <inheritdoc />
    public override string Composer => "EditNaturalClass";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["natural-classes"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("target", IdRole.Target, required: true),
        Field.Ids("expectedMembers", required: true),
        Field.Ids("members", required: true));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft,
            ToolText: new(25, count => $"Draft now has {count} member changes. Review RelatedObjects before Finalize; nothing touches the live project until Apply."));

    /// <inheritdoc />
    public override ReplacementRule? Replaces { get; } = ReplacementRule.SameTarget(
        PhNCSegmentsSegmentsOperationKinds.AddRefSegments, PhNCSegmentsSegmentsOperationKinds.RemoveRefSegments);

    /// <inheritdoc />
    public override EditNaturalClassIntent Parse(JsonElement authored) =>
        EditNaturalClassIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, EditNaturalClassIntent intent) =>
        EditNaturalClassComposer.Build(context.Cache, intent);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> LowerReplacing(
        ComposeContext context, EditNaturalClassIntent intent) =>
        EditNaturalClassComposer.Build(context.Cache, intent, checkExpected: false);

    /// <inheritdoc />
    public override IReadOnlyList<ComposedRelatedObject>? RelatedObjects(LcmCache cache, EditNaturalClassIntent intent) =>
        EditNaturalClassComposer.ReadAffectedUsers(cache, intent.Target)
            .Concat(EditNaturalClassComposer.ReadCodelessMemberWarnings(cache, intent)).ToArray();
}
