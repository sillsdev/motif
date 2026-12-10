using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Sets the part of speech of every stem a query selects, as one reviewed intent.</summary>
internal sealed class SetStemPartOfSpeechByQueryDefinition : ComposerDefinition<SetStemPartOfSpeechByQueryIntent>
{
    private static readonly IntentShape QueryShape = IntentShape.Of(
        Field.Id("category"), Field.Text("finalLetters"), Field.Id("hasFeature"), Field.Id("lacksFeature"),
        Field.Text("glossContains"));

    /// <inheritdoc />
    public override string Verb => "compose-set-stem-part-of-speech-by-query";

    /// <inheritdoc />
    public override string Composer => "SetStemPartOfSpeechByQuery";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["lexical-entries-and-glosses"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Nested("query", QueryShape, required: true),
        Field.Id("partOfSpeech", required: true),
        Field.Number("expectedCount"));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_set_stem_part_of_speech_by_query", AgentTool: false);

    /// <inheritdoc />
    public override SetStemPartOfSpeechByQueryIntent Parse(JsonElement authored) =>
        SetStemPartOfSpeechByQueryIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, SetStemPartOfSpeechByQueryIntent intent) =>
        SetStemPartOfSpeechByQueryComposer.Build(context.Cache, intent);

    /// <inheritdoc />
    public override IReadOnlyList<ComposedRelatedObject>? RelatedObjects(LcmCache cache, SetStemPartOfSpeechByQueryIntent intent) =>
        SetStemPartOfSpeechByQueryComposer.Summarize(cache, intent);
}
