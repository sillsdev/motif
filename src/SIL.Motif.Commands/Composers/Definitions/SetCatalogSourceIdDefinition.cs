using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Sets or clears <c>CatalogSourceId</c> on a PartOfSpeech, FsComplexFeature, FsClosedFeature, FsFeatStrucType, or FsSymFeatVal.</summary>
internal sealed class SetCatalogSourceIdDefinition : ComposerDefinition<SetCatalogSourceIdIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-set-catalog-source-id";

    /// <inheritdoc />
    public override string Composer => "SetCatalogSourceId";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["inflection-features", "noun-class-and-gender"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("target", IdRole.Target, required: true),
        Field.Text("catalogSourceId", required: true, nullable: true));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_set_catalog_source_id");

    /// <inheritdoc />
    public override SetCatalogSourceIdIntent Parse(JsonElement authored) =>
        SetCatalogSourceIdIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, SetCatalogSourceIdIntent intent) =>
        SetCatalogSourceIdComposer.Build(context.Cache, intent);
}
