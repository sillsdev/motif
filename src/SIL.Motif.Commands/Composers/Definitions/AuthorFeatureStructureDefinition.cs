using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Gives a stem, inflectional affix, or derivational affix MSA an initially empty feature structure.</summary>
internal sealed class AuthorFeatureStructureDefinition : ComposerDefinition<AuthorFeatureStructureIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-author-feature-structure";

    /// <inheritdoc />
    public override string Composer => "AuthorFeatureStructure";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["inflection-features"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("msa", IdRole.Target, required: true),
        Field.Text("side"));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_add_feature_structure",
            CliUsage: "compose-author-feature-structure --draft <name> --project <fwdata> --intent '{\"msa\":...}' [--json]",
            ToolText: new(10, count => $"Draft now has {count} changes. Read motif_guide(topic=feature-conditioned-slots) before adding any feature values.",
                Notes: "\nDraftName: The name of the Draft being authored.\nIntentJson: Closed {msa, side?} input naming the exact canonical MSA identity; side (from or to) is required for a derivational affix and refused otherwise. Its MsFeatures, InflFeats, FromMsFeatures or ToMsFeatures owning slot must be unoccupied; a present structure is refused even with no selections. Inflectional affix features are word requirements. Use the returned structure identity for selections."));

    /// <inheritdoc />
    public override AuthorFeatureStructureIntent Parse(JsonElement authored) =>
        AuthorFeatureStructureIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, AuthorFeatureStructureIntent intent) =>
        AuthorFeatureStructureComposer.Build(context.Cache, intent);
}
