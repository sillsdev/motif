using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Deletes one compound rule; the Dry Run warning lists what refers to it.</summary>
internal sealed class DeleteCompoundRuleDefinition : ComposerDefinition<DeleteCompoundRuleIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-delete-compound-rule";

    /// <inheritdoc />
    public override string Composer => "DeleteCompoundRule";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["compounding"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("target", IdRole.Target, required: true),
        Field.Text("expectedName", required: true));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_delete_compound_rule", AgentTool: false);

    /// <inheritdoc />
    public override DeleteCompoundRuleIntent Parse(JsonElement authored) => DeleteCompoundRuleIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, DeleteCompoundRuleIntent intent) =>
        DeleteCompoundRuleComposer.Build(context.Cache, intent);
}
