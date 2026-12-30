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
        new(CommandSurface.Released, AgentClass.Draft,
            ToolText: new(115, count => $"Draft now has {count} changes. Run motif_dry_run and a bounded motif_trial, revise, then Finalize; nothing touches the live project until Apply."));

    private static readonly HashSet<string> SlotOperationKinds = new(StringComparer.Ordinal)
    {
        MoInflAffixTemplatePrefixSlotsOperationKinds.AddRefPrefixSlots,
        MoInflAffixTemplatePrefixSlotsOperationKinds.RemoveRefPrefixSlots,
        MoInflAffixTemplatePrefixSlotsOperationKinds.MovePrefixSlots,
        MoInflAffixTemplateSuffixSlotsOperationKinds.AddRefSuffixSlots,
        MoInflAffixTemplateSuffixSlotsOperationKinds.RemoveRefSuffixSlots,
        MoInflAffixTemplateSuffixSlotsOperationKinds.MoveSuffixSlots,
    };

    private static readonly HashSet<string> NameOperationKinds = new(StringComparer.Ordinal)
    {
        MoInflAffixTemplateNameOperationKinds.SetName,
        MoInflAffixTemplateNameOperationKinds.ClearName,
    };

    /// <inheritdoc />
    public override ReplacementRule? Replaces { get; } = ReplacementRule.SameTargetWhere(
        MatchesAuthoredSection,
        MoInflAffixTemplatePrefixSlotsOperationKinds.AddRefPrefixSlots,
        MoInflAffixTemplatePrefixSlotsOperationKinds.RemoveRefPrefixSlots,
        MoInflAffixTemplatePrefixSlotsOperationKinds.MovePrefixSlots,
        MoInflAffixTemplateSuffixSlotsOperationKinds.AddRefSuffixSlots,
        MoInflAffixTemplateSuffixSlotsOperationKinds.RemoveRefSuffixSlots,
        MoInflAffixTemplateSuffixSlotsOperationKinds.MoveSuffixSlots,
        MoInflAffixTemplateNameOperationKinds.SetName,
        MoInflAffixTemplateNameOperationKinds.ClearName);

    internal static bool IsSlotOperation(string kind) => SlotOperationKinds.Contains(kind);

    internal static bool IsNameOperation(string kind) => NameOperationKinds.Contains(kind);

    internal static string? NameWritingSystem(OperationEnvelope operation) =>
        NameOperationKinds.Contains(operation.Kind) &&
        operation.After is { ValueKind: JsonValueKind.Object } after &&
        after.TryGetProperty("ws", out var wsProperty) &&
        wsProperty.ValueKind == JsonValueKind.String
            ? wsProperty.GetString()
            : null;

    private static bool MatchesAuthoredSection(JsonElement authored, OperationEnvelope operation)
    {
        if (authored.ValueKind != JsonValueKind.Object) return false;
        if (SlotOperationKinds.Contains(operation.Kind))
            return authored.TryGetProperty("expectedPrefixSlots", out _) ||
                   authored.TryGetProperty("prefixSlots", out _) ||
                   authored.TryGetProperty("expectedSuffixSlots", out _) ||
                   authored.TryGetProperty("suffixSlots", out _);
        if (NameWritingSystem(operation) is { } operationWs)
            return authored.TryGetProperty("writingSystem", out var wsProperty) &&
                   wsProperty.ValueKind == JsonValueKind.String &&
                   wsProperty.GetString() is { } ws &&
                   string.Equals(operationWs, ws, StringComparison.OrdinalIgnoreCase);
        return false;
    }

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
