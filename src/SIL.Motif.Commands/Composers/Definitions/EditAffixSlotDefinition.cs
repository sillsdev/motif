using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands;

/// <summary>Changes whether one existing inflectional affix slot is optional, renames it, or both.</summary>
internal sealed class EditAffixSlotDefinition : ComposerDefinition<EditAffixSlotIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-edit-affix-slot";

    /// <inheritdoc />
    public override string Composer => "EditAffixSlot";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["affix-slots-and-templates"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("target", IdRole.Target, required: true),
        Field.Flag("expectedOptional"),
        Field.Flag("optional"),
        Field.Text("writingSystem"),
        Field.Text("expectedName"),
        Field.Text("name"))
        .Together("expectedOptional", "optional")
        .Together("writingSystem", "expectedName", "name");

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft,
            ToolText: new(110, count => $"Draft now has {count} changes. Run motif_dry_run and a bounded motif_trial, revise, then Finalize; nothing touches the live project until Apply."));

    /// <inheritdoc />
    public override ReplacementRule? Replaces { get; } = ReplacementRule.SameTarget(
        MoInflAffixSlotOptionalOperationKinds.SetOptional, MoInflAffixSlotOptionalOperationKinds.ClearOptional,
        MoInflAffixSlotNameOperationKinds.SetName, MoInflAffixSlotNameOperationKinds.ClearName);

    /// <inheritdoc />
    public override EditAffixSlotIntent Parse(JsonElement authored) =>
        EditAffixSlotIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, EditAffixSlotIntent intent) =>
        EditAffixSlotComposer.Build(context.Cache, intent);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> LowerReplacing(
        ComposeContext context, EditAffixSlotIntent intent) =>
        EditAffixSlotComposer.Build(context.Cache, intent, checkExpected: false);

    /// <inheritdoc />
    public override IReadOnlyList<ComposedRelatedObject>? RelatedObjects(LcmCache cache, EditAffixSlotIntent intent) =>
        EditAffixSlotComposer.ReadAffectedUsers(cache, intent);
}
