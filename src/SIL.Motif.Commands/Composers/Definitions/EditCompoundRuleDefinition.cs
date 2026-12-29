using System.Text.Json;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Commands.Catalog;

namespace SIL.Motif.Commands;

/// <summary>Turns one compound rule off or on and sets its members, result inflection class and repeat count.</summary>
internal sealed class EditCompoundRuleDefinition : ComposerDefinition<EditCompoundRuleIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-edit-compound-rule";

    /// <inheritdoc />
    public override string Composer => "EditCompoundRule";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["compounding"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("target", IdRole.Target, required: true),
        Field.Flag("expectedDisabled"),
        Field.Flag("disabled"),
        Field.Ids("leftExceptionFeatures", IdRole.Reference),
        Field.Ids("rightExceptionFeatures", IdRole.Reference),
        Field.Id("resultInflectionClass", IdRole.Reference),
        Field.Flag("clearResultInflectionClass"),
        Field.Id("leftPartOfSpeech", IdRole.Reference),
        Field.Id("rightPartOfSpeech", IdRole.Reference),
        Field.Flag("inflectBeforeCompounding"),
        Field.Flag("deriveBeforeCompounding"),
        Field.Number("expectedMaxApps"),
        Field.Number("maxApps"));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_edit_compound_rule");

    /// <inheritdoc />
    public override EditCompoundRuleIntent Parse(JsonElement authored) => EditCompoundRuleIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, EditCompoundRuleIntent intent) =>
        EditCompoundRuleComposer.Build(context.Cache, intent);
}
