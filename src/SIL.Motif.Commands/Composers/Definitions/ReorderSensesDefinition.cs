using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Reorders an entry's top-level senses while keeping every sense id, analysis, example and sub-sense unchanged.</summary>
internal sealed class ReorderSensesDefinition : ComposerDefinition<ReorderSensesIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-reorder-senses";

    /// <inheritdoc />
    public override string Composer => "ReorderSenses";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["senses-and-definitions", "lexical-entries-and-glosses"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("entry", IdRole.Target, required: true),
        Field.Ids("senses", IdRole.Reference, required: true),
        Field.Ids("expectedSenses", IdRole.Reference));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_reorder_senses");

    /// <inheritdoc />
    public override ReorderSensesIntent Parse(JsonElement authored) =>
        ReorderSensesIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, ReorderSensesIntent intent) =>
        ReorderSensesComposer.Build(context.Cache, intent, context.MintId);
}
