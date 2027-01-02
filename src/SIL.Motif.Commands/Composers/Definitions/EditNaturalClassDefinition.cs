using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands;

/// <summary>Changes the segment members of one existing natural class, renames it or changes its abbreviation, or both.</summary>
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
        Field.Ids("expectedMembers"),
        Field.Ids("members"),
        Field.Text("writingSystem"),
        Field.Text("expectedName"),
        Field.Text("name"),
        Field.Text("expectedAbbreviation"),
        Field.Text("abbreviation"))
        .Together("expectedMembers", "members")
        .Together("expectedName", "name")
        .Together("expectedAbbreviation", "abbreviation");

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft,
            ToolText: new(25, count => $"Draft now has {count} member changes. Review RelatedObjects before Finalize; nothing touches the live project until Apply."));

    private static readonly HashSet<string> MemberOperationKinds = new(StringComparer.Ordinal)
    {
        PhNCSegmentsSegmentsOperationKinds.AddRefSegments,
        PhNCSegmentsSegmentsOperationKinds.RemoveRefSegments,
    };

    private static readonly HashSet<string> NameOperationKinds = new(StringComparer.Ordinal)
    {
        PhNaturalClassNameOperationKinds.SetName,
        PhNaturalClassNameOperationKinds.ClearName,
    };

    private static readonly HashSet<string> AbbreviationOperationKinds = new(StringComparer.Ordinal)
    {
        PhNaturalClassAbbreviationOperationKinds.SetAbbreviation,
        PhNaturalClassAbbreviationOperationKinds.ClearAbbreviation,
    };

    /// <inheritdoc />
    public override ReplacementRule? Replaces { get; } = ReplacementRule.SameTargetWhere(
        MatchesAuthoredSection,
        PhNCSegmentsSegmentsOperationKinds.AddRefSegments,
        PhNCSegmentsSegmentsOperationKinds.RemoveRefSegments,
        PhNaturalClassNameOperationKinds.SetName,
        PhNaturalClassNameOperationKinds.ClearName,
        PhNaturalClassAbbreviationOperationKinds.SetAbbreviation,
        PhNaturalClassAbbreviationOperationKinds.ClearAbbreviation);

    internal static bool IsMemberOperation(string kind) => MemberOperationKinds.Contains(kind);

    internal static bool IsNameOperation(string kind) => NameOperationKinds.Contains(kind);

    internal static bool IsAbbreviationOperation(string kind) => AbbreviationOperationKinds.Contains(kind);

    internal static string? LabelWritingSystem(OperationEnvelope operation) =>
        (NameOperationKinds.Contains(operation.Kind) || AbbreviationOperationKinds.Contains(operation.Kind)) &&
        operation.After is { ValueKind: JsonValueKind.Object } after &&
        after.TryGetProperty("ws", out var wsProperty) &&
        wsProperty.ValueKind == JsonValueKind.String
            ? wsProperty.GetString()
            : null;

    internal static bool MatchesAuthoredSection(JsonElement authored, OperationEnvelope operation)
    {
        if (authored.ValueKind != JsonValueKind.Object) return false;
        if (MemberOperationKinds.Contains(operation.Kind))
            return authored.TryGetProperty("expectedMembers", out _) ||
                   authored.TryGetProperty("members", out _);
        if (LabelWritingSystem(operation) is not { } operationWs) return false;
        if (!authored.TryGetProperty("writingSystem", out var wsProperty) ||
            wsProperty.ValueKind != JsonValueKind.String ||
            wsProperty.GetString() is not { } ws ||
            !string.Equals(operationWs, ws, StringComparison.OrdinalIgnoreCase))
            return false;
        return NameOperationKinds.Contains(operation.Kind)
            ? authored.TryGetProperty("expectedName", out _) || authored.TryGetProperty("name", out _)
            : authored.TryGetProperty("expectedAbbreviation", out _) || authored.TryGetProperty("abbreviation", out _);
    }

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
            .Concat(EditNaturalClassComposer.ReadCodelessMemberWarnings(cache, intent))
            .Concat(EditNaturalClassComposer.ReadRewrittenEnvironments(cache, intent)).ToArray();
}
