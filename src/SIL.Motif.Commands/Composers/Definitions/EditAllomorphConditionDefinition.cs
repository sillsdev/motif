using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands;

/// <summary>Replaces the conditions on one existing allomorph after checking its current references.</summary>
internal sealed class EditAllomorphConditionDefinition : ComposerDefinition<EditAllomorphConditionIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-edit-allomorph-condition";

    /// <inheritdoc />
    public override string Composer => "EditAllomorphCondition";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["conditioned-allomorphy"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("target", IdRole.Target, required: true),
        Field.Choice("field", ["phoneEnv", "position"], required: true),
        Field.Ids("expectedEnvironments", required: true),
        Field.Ids("environments", required: true));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, HandWrittenTool: true);

    /// <inheritdoc />
    public override ReplacementRule? Replaces { get; } = ReplacementRule.SameTarget(
        MoStemAllomorphPhoneEnvOperationKinds.AddRefPhoneEnv,
        MoStemAllomorphPhoneEnvOperationKinds.RemoveRefPhoneEnv,
        MoAffixAllomorphPhoneEnvOperationKinds.AddRefPhoneEnv,
        MoAffixAllomorphPhoneEnvOperationKinds.RemoveRefPhoneEnv,
        MoAffixAllomorphPositionOperationKinds.AddRefPosition,
        MoAffixAllomorphPositionOperationKinds.RemoveRefPosition,
        MoAffixAllomorphPositionOperationKinds.MovePosition);

    /// <inheritdoc />
    public override EditAllomorphConditionIntent Parse(JsonElement authored) =>
        EditAllomorphConditionIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(
        ComposeContext context, EditAllomorphConditionIntent intent) =>
        EditAllomorphConditionComposer.Build(context.Cache, intent);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> LowerReplacing(
        ComposeContext context, EditAllomorphConditionIntent intent) =>
        EditAllomorphConditionComposer.Build(context.Cache, intent, checkExpected: false);
}
