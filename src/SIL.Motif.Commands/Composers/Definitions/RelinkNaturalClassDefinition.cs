using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Moves explicitly declared environment and rewrite-rule context users to a replacement class created in the Draft.</summary>
internal sealed class RelinkNaturalClassDefinition : ComposerDefinition<RelinkNaturalClassIntent>
{
    private static readonly IntentShape EnvironmentRelink = IntentShape.Of(
        Field.Id("target", IdRole.Target, required: true),
        Field.Nested("expectedLeft", AuthorEnvironmentDefinition.Context, required: true, many: true),
        Field.Nested("expectedRight", AuthorEnvironmentDefinition.Context, required: true, many: true));

    /// <inheritdoc />
    public override string Verb => "compose-relink-natural-class";

    /// <inheritdoc />
    public override string Composer => "RelinkNaturalClass";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["natural-classes", "phonological-rules"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("source", IdRole.Reference, required: true),
        Field.Id("replacement", IdRole.Reference, required: true),
        Field.Id("replacementCreationOperation", IdRole.Opaque, required: true),
        Field.Nested("environments", EnvironmentRelink, required: true, many: true),
        Field.Ids("ruleContexts", IdRole.Target, required: true));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_relink_natural_class",
            ToolText: new(30, count => $"Draft now has {count} relinks. Review RelatedObjects against the declared scope; nothing touches the live project until Apply."));

    /// <inheritdoc />
    public override RelinkNaturalClassIntent Parse(JsonElement authored) => RelinkNaturalClassIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, RelinkNaturalClassIntent intent) =>
        RelinkNaturalClassComposer.Build(context.Cache, intent);

    /// <inheritdoc />
    public override void ValidateAppend(
        IReadOnlyList<OperationEnvelope> staged, RelinkNaturalClassIntent intent, IReadOnlyList<OperationEnvelope> additions) =>
        RelinkNaturalClassComposer.RequireEarlierCreation(staged, intent, additions);

    /// <inheritdoc />
    public override IReadOnlyList<ComposedRelatedObject>? RelatedObjects(LcmCache cache, RelinkNaturalClassIntent intent) =>
        EditNaturalClassComposer.ReadAffectedUsers(cache, intent.Source);
}
