using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands;

/// <summary>Sets the ordered prefix and suffix slots of one affix template, renames it, or both.</summary>
internal sealed class EditAffixTemplateDefinition : ComposerDefinition<EditAffixTemplateIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-edit-affix-template";

    /// <inheritdoc />
    public override string Composer => "EditAffixTemplate";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["affix-slots-and-templates"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("target", IdRole.Target, required: true),
        Field.Ids("expectedPrefixSlots"),
        Field.Ids("prefixSlots"),
        Field.Ids("expectedSuffixSlots"),
        Field.Ids("suffixSlots"),
        Field.Text("writingSystem"),
        Field.Text("expectedName"),
        Field.Text("name"))
        .Together("expectedPrefixSlots", "prefixSlots", "expectedSuffixSlots", "suffixSlots")
        .Together("writingSystem", "expectedName", "name");

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, HandWrittenTool: true);

    /// <inheritdoc />
    public override ReplacementRule? Replaces { get; } = ReplacementRule.SameTarget(
        MoInflAffixTemplatePrefixSlotsOperationKinds.AddRefPrefixSlots,
        MoInflAffixTemplatePrefixSlotsOperationKinds.RemoveRefPrefixSlots,
        MoInflAffixTemplatePrefixSlotsOperationKinds.MovePrefixSlots,
        MoInflAffixTemplateSuffixSlotsOperationKinds.AddRefSuffixSlots,
        MoInflAffixTemplateSuffixSlotsOperationKinds.RemoveRefSuffixSlots,
        MoInflAffixTemplateSuffixSlotsOperationKinds.MoveSuffixSlots,
        MoInflAffixTemplateNameOperationKinds.SetName,
        MoInflAffixTemplateNameOperationKinds.ClearName);

    /// <inheritdoc />
    public override EditAffixTemplateIntent Parse(JsonElement authored) =>
        EditAffixTemplateIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, EditAffixTemplateIntent intent) =>
        EditAffixTemplateComposer.Build(context.Cache, intent);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> LowerReplacing(
        ComposeContext context, EditAffixTemplateIntent intent) =>
        EditAffixTemplateComposer.Build(context.Cache, intent, checkExpected: false);
}
