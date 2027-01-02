using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands;

/// <summary>Sets or clears the feature constraints of one feature-defined natural class, renames it or changes its abbreviation, or both.</summary>
internal sealed class EditNaturalClassFeaturesDefinition : ComposerDefinition<EditNaturalClassFeaturesIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-edit-natural-class-features";

    /// <inheritdoc />
    public override string Composer => "EditNaturalClassFeatures";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["natural-classes"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("target", IdRole.Target, required: true),
        Field.Nested("set", IntentShape.Of(
            Field.Id("feature", IdRole.Reference, required: true),
            Field.Id("value", IdRole.Reference, required: true)), many: true),
        Field.Ids("clear", IdRole.Reference),
        Field.Text("writingSystem"),
        Field.Text("expectedName"),
        Field.Text("name"),
        Field.Text("expectedAbbreviation"),
        Field.Text("abbreviation"))
        .Together("expectedName", "name")
        .Together("expectedAbbreviation", "abbreviation");

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_edit_natural_class_features");

    /// <inheritdoc />
    public override ReplacementRule? Replaces { get; } = ReplacementRule.SameTargetWhere(
        EditNaturalClassDefinition.MatchesAuthoredSection,
        PhNaturalClassNameOperationKinds.SetName,
        PhNaturalClassNameOperationKinds.ClearName,
        PhNaturalClassAbbreviationOperationKinds.SetAbbreviation,
        PhNaturalClassAbbreviationOperationKinds.ClearAbbreviation);

    /// <inheritdoc />
    public override EditNaturalClassFeaturesIntent Parse(JsonElement authored) =>
        EditNaturalClassFeaturesIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, EditNaturalClassFeaturesIntent intent) =>
        EditNaturalClassFeaturesComposer.Build(context.Cache, intent, context.MintId);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> LowerReplacing(
        ComposeContext context, EditNaturalClassFeaturesIntent intent) =>
        EditNaturalClassFeaturesComposer.Build(context.Cache, intent, context.MintId, checkExpected: false);

    /// <inheritdoc />
    public override IReadOnlyList<ComposedRelatedObject>? RelatedObjects(LcmCache cache, EditNaturalClassFeaturesIntent intent)
    {
        var users = EditNaturalClassComposer.ReadAffectedUsers(cache, intent.Target);
        var membership = intent.Set.Count > 0 || intent.Clear.Count > 0
            ? NaturalClassMembershipChanges.ReportFeatureEdit(
                cache, new EditFeatureValuesIntent(intent.Target, intent.Set, intent.Clear), targetIsClass: true)
            : [];
        var rewritten = NaturalClassRenameAuthoring.ReadRewrittenEnvironments(
            cache, intent.Target, intent.Rename, "EditNaturalClassFeatures");
        return users.Concat(membership).Concat(rewritten)
            .DistinctBy(item => (item.Kind, item.Id)).ToArray();
    }
}
