using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Moves an entry's stem analysis to another inflection class and retires listed alternate stem allomorphs.</summary>
internal sealed class ReclassifyEntryDefinition : ComposerDefinition<ReclassifyEntryIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-reclassify-entry";

    /// <inheritdoc />
    public override string Composer => "ReclassifyEntry";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["inflection-classes", "stem-alternation"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("entry", IdRole.Target, required: true),
        Field.Id("msa", IdRole.Target),
        Field.Id("expectedInflectionClass", nullable: true),
        Field.Id("inflectionClass", required: true, nullable: true),
        Field.Flag("clearFeatures"),
        Field.Ids("retireAllomorphs", IdRole.Reference),
        Field.Flag("clearStemNames"));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_reclassify_entry", AgentTool: false);

    /// <inheritdoc />
    public override bool ScopeDependenciesToOperation => true;

    /// <inheritdoc />
    public override ReclassifyEntryIntent Parse(JsonElement authored) => ReclassifyEntryIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, ReclassifyEntryIntent intent) =>
        ReclassifyEntryComposer.Build(context.Cache, intent, context.MintId);

    /// <inheritdoc />
    public override IReadOnlyList<ComposedRelatedObject>? RelatedObjects(LcmCache cache, ReclassifyEntryIntent intent) =>
        ReclassifyEntryComposer.ReadWarnings(cache, intent);
}
