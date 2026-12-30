using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands;

/// <summary>Sets the Disabled and/or Adjacency field on one flat allomorph or morpheme ad hoc prohibition.</summary>
internal sealed class EditAdhocProhibitionDefinition : ComposerDefinition<EditAdhocProhibitionIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-edit-adhoc-prohibition";

    /// <inheritdoc />
    public override string Composer => "EditAdhocProhibition";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["conditioned-allomorphy"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("target", IdRole.Target, required: true),
        Field.Flag("expectedDisabled"),
        Field.Flag("disabled"),
        Field.Choice("expectedAdjacency", AdhocProhibitionPayload.Adjacencies),
        Field.Choice("adjacency", AdhocProhibitionPayload.Adjacencies));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft,
            ToolText: new(105, count => $"Draft now has {count} changes. Run motif_dry_run and a bounded motif_trial, revise, then Finalize; nothing touches the live project until Apply.",
                UnlistedChoices: ["adjacency", "expected_adjacency"]));

    /// <inheritdoc />
    public override EditAdhocProhibitionIntent Parse(JsonElement authored) =>
        EditAdhocProhibitionIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, EditAdhocProhibitionIntent intent) =>
        EditAdhocProhibitionComposer.Build(context.Cache, intent);

    /// <inheritdoc />
    public override void ValidateAppend(
        IReadOnlyList<OperationEnvelope> staged,
        EditAdhocProhibitionIntent intent,
        IReadOnlyList<OperationEnvelope> additions)
    {
        var all = staged.Concat(additions).Where(operation => operation.Target is not null).ToArray();
        var disabledTargets = all
            .Where(operation => operation.Kind is MoAdhocProhibDisabledOperationKinds.SetDisabled or
                MoAdhocProhibDisabledOperationKinds.ClearDisabled)
            .GroupBy(operation => operation.Target!.Value);
        if (disabledTargets.Any(group => group.Count() > 1))
            throw new InvalidOperationException(
                "A Draft may contain only one write to an ad hoc prohibition's Disabled field.");
        var adjacencyTargets = all
            .Where(operation => operation.Kind == MoAdhocProhibAdjacencyOperationKinds.SetAdjacency)
            .GroupBy(operation => operation.Target!.Value);
        if (adjacencyTargets.Any(group => group.Count() > 1))
            throw new InvalidOperationException(
                "A Draft may contain only one write to an ad hoc prohibition's Adjacency field.");
    }
}
