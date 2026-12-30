using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands;

/// <summary>Changes the slots assigned to one existing inflectional affix MSA.</summary>
internal sealed class EditInflectionalAffixDefinition : ComposerDefinition<EditInflectionalAffixIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-edit-inflectional-affix";

    /// <inheritdoc />
    public override string Composer => "EditInflectionalAffix";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["affix-slots-and-templates"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("target", IdRole.Target, required: true),
        Field.Ids("expectedSlots", required: true),
        Field.Ids("slots", required: true));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft,
            ToolText: new(120, count => $"Draft now has {count} changes. Run motif_dry_run and a bounded motif_trial, revise, then Finalize; nothing touches the live project until Apply."));

    /// <inheritdoc />
    public override ReplacementRule? Replaces { get; } = ReplacementRule.SameTarget(
        MoInflAffMsaSlotsOperationKinds.AddRefSlots, MoInflAffMsaSlotsOperationKinds.RemoveRefSlots);

    /// <inheritdoc />
    public override EditInflectionalAffixIntent Parse(JsonElement authored) =>
        EditInflectionalAffixIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, EditInflectionalAffixIntent intent) =>
        EditInflectionalAffixComposer.Build(context.Cache, intent);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> LowerReplacing(
        ComposeContext context, EditInflectionalAffixIntent intent) =>
        EditInflectionalAffixComposer.Build(context.Cache, intent, checkExpected: false);
}
