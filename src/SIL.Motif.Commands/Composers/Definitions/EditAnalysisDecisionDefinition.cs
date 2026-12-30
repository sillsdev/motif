using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Stages a decision about an existing analysis or wordform; Trial Answer intents are routed by AnswerSession.</summary>
internal sealed class EditAnalysisDecisionDefinition : ComposerDefinition<EditAnalysisDecisionIntent>
{
    private static readonly IntentShape IntendedFormShape = IntentShape.Of(
        Field.Text("form", required: true),
        Field.Text("writingSystem", required: true));

    private static readonly IntentShape MorphShape = IntentShape.Of(
        Field.Id("form", IdRole.Reference),
        Field.Id("msa", IdRole.Reference),
        Field.Id("inflType", IdRole.Reference),
        Field.Id("sense", IdRole.Reference),
        Field.Text("guessedString"));

    /// <inheritdoc />
    public override string Verb => "compose-edit-analysis-decision";

    /// <inheritdoc />
    public override string Composer => "EditAnalysisDecision";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["texts-and-analyses"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Choice("decision", ["approve", "disapprove", "misspelled", "add-reading"]),
        Field.Text("change"),
        Field.Text("group"),
        Field.Text("rationale"),
        Field.Id("wordform", IdRole.Reference),
        Field.Nested("intendedForm", IntendedFormShape).WithoutSchemaDescription(),
        Field.Text("note"),
        Field.Nested("morphs", MorphShape, many: true),
        Field.Id("analysis", IdRole.Reference).OmitFromSchema(),
        Field.Flag("promote", trueOnly: true).OmitFromSchema());

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(
            CommandSurface.Released,
            AgentClass.Draft,
            ToolName: "motif_decide_analysis",
            CliUsage: "compose-edit-analysis-decision --draft <name> --project <fwdata> (--intent '<closed intent JSON>' | --changes-tsv <file>) [--json]",
            ToolText: new(140, count => $"Draft now has {count} changes. Run motif_dry_run, revise, then Finalize; nothing touches the live project until Apply.",
                Descriptions: new Dictionary<string, string>
                    {
                        ["draft"] = "The draft name from motif_start_proposal.",
                        ["morphs/sense"] = "Id of the lexical sense to attach to the morph bundle.",
                    }));

    /// <inheritdoc />
    public override EditAnalysisDecisionIntent Parse(JsonElement authored) =>
        EditAnalysisDecisionIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, EditAnalysisDecisionIntent intent) =>
        EditAnalysisDecisionComposer.Build(context.Cache, intent);
}
