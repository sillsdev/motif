using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands;

/// <summary>Reorders all existing alternate forms on one lexical entry.</summary>
internal sealed class OrderAllomorphsDefinition : ComposerDefinition<OrderAllomorphsIntent>
{
    /// <inheritdoc />
    public override string Verb => "order-allomorphs";

    /// <inheritdoc />
    public override string Composer => "OrderAllomorphs";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["conditioned-allomorphy"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("target", IdRole.Target, required: true),
        Field.Ids("expectedAlternates", required: true),
        Field.Ids("alternates", required: true));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_order_allomorphs",
            ToolText: new(130, count => $"Draft now has {count} moves. Run motif_dry_run and motif_trial, revise, then Finalize; nothing touches the live project until Apply."));

    /// <inheritdoc />
    public override ReplacementRule? Replaces { get; } = ReplacementRule.SameTarget(
        LexEntryAlternateFormsOperationKinds.MoveAlternateForms);

    /// <inheritdoc />
    public override OrderAllomorphsIntent Parse(JsonElement authored) =>
        OrderAllomorphsIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, OrderAllomorphsIntent intent) =>
        OrderAllomorphsComposer.Build(context.Cache, intent);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> LowerReplacing(
        ComposeContext context, OrderAllomorphsIntent intent) =>
        OrderAllomorphsComposer.Build(context.Cache, intent, checkExpected: false);
}
