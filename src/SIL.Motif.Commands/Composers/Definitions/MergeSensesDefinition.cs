using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Merges one sense into another sense of the same owner, so the two become one sense.</summary>
internal sealed class MergeSensesDefinition : ComposerDefinition<MergeSensesIntent>
{
    public override string Verb => "compose-merge-senses";
    public override string Composer => "MergeSenses";
    public override IReadOnlyList<string> Subjects { get; } = ["senses-and-definitions", "lexical-entries-and-glosses"];
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("sense", IdRole.Target, required: true),
        Field.Id("into", IdRole.Reference, required: true),
        Field.Flag("force"));
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_merge_senses");
    public override MergeSensesIntent Parse(JsonElement authored) => MergeSensesIntentParser.Parse(authored);
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, MergeSensesIntent intent) =>
        MergeSensesComposer.Build(context.Cache, intent);
}
