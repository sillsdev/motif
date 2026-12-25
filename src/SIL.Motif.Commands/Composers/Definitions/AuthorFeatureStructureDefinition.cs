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
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_add_feature_structure", HandWrittenTool: true,
            CliUsage: "compose-author-feature-structure --draft <name> --project <fwdata> --intent '{\"msa\":...}' [--json]");

    /// <inheritdoc />
    public override AuthorFeatureStructureIntent Parse(JsonElement authored) =>
        AuthorFeatureStructureIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, AuthorFeatureStructureIntent intent) =>
        AuthorFeatureStructureComposer.Build(context.Cache, intent);
}
